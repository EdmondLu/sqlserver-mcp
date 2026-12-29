using System.Text;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

internal sealed record DecodedSqlFile(
    string FullPath,
    string Text,
    string EncodingName,
    long ByteLength);

internal static class SqlFileTextDecoder
{
    internal const long MaxCompareFileBytes = 10 * 1024 * 1024;
    public const int MaxSqlFileBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Le = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Be = new(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictGb18030;

    static SqlFileTextDecoder()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        StrictGb18030 = Encoding.GetEncoding(
            54936,
            EncoderFallback.ExceptionFallback,
            DecoderFallback.ExceptionFallback);
    }

    internal static async Task<(FileInfo File, string Text)> ReadCompareFileAsync(
        string filePath, CancellationToken cancellationToken)
    {
        var file = GetReadableCompareFile(filePath);
        var decoded = await SqlFileTextDecoder.ReadSqlFileAsync(file.FullName, cancellationToken, MaxCompareFileBytes);
        return (file, decoded.Text);
    }

    internal static FileInfo GetReadableCompareFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "filePath is required.");
        }

        if (!Path.IsPathFullyQualified(filePath))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "filePath must be an absolute path.",
                filePath,
                "Pass the full local path to the .sql file.");
        }

        var file = new FileInfo(filePath);
        if (!file.Exists)
        {
            throw new SqlMcpException(ErrorCodes.LocalMissing, "Local compare file was not found.", file.FullName);
        }

        if (file.Length > MaxCompareFileBytes)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Local compare file is too large.",
                $"{file.FullName} is {file.Length} bytes; max is {MaxCompareFileBytes} bytes.",
                "Pass a smaller SQL file.");
        }

        return file;
    }

    public static async Task<DecodedSqlFile> ReadSqlFileAsync(
        string filePath,
        CancellationToken cancellationToken,
        long maxBytes = MaxSqlFileBytes)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "filePath is required.");
        }

        if (!Path.IsPathFullyQualified(filePath))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "filePath must be an absolute path.",
                filePath,
                "Pass the full local path to the .sql file.");
        }

        var file = new FileInfo(filePath);
        if (!file.Exists)
        {
            throw new SqlMcpException(ErrorCodes.LocalMissing, "Local SQL file was not found.", file.FullName);
        }

        if (file.Length > maxBytes)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Local SQL file is too large.",
                $"{file.FullName} is {file.Length} bytes; max is {maxBytes} bytes.",
                "Pass a smaller SQL file.");
        }

        var bytes = await File.ReadAllBytesAsync(file.FullName, cancellationToken);
        var (text, encodingName) = DecodeBytes(bytes, file.FullName);
        return new DecodedSqlFile(file.FullName, text, encodingName, bytes.LongLength);
    }

    public static (string Text, string EncodingName) DecodeBytes(ReadOnlySpan<byte> bytes, string? sourceName = null)
    {
        if (bytes.Length == 0)
        {
            return (string.Empty, "utf-8");
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            try
            {
                return (StrictUtf8NoBom.GetString(bytes[3..]), "utf-8-bom");
            }
            catch (DecoderFallbackException ex)
            {
                throw BuildDecodeFailedException(sourceName, "Invalid UTF-8 byte sequence after UTF-8 BOM.", ex);
            }
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            try
            {
                return (StrictUtf16Le.GetString(bytes[2..]), "utf-16le-bom");
            }
            catch (DecoderFallbackException ex)
            {
                throw BuildDecodeFailedException(sourceName, "Invalid UTF-16LE byte sequence.", ex);
            }
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            try
            {
                return (StrictUtf16Be.GetString(bytes[2..]), "utf-16be-bom");
            }
            catch (DecoderFallbackException ex)
            {
                throw BuildDecodeFailedException(sourceName, "Invalid UTF-16BE byte sequence.", ex);
            }
        }

        if (bytes.IndexOf((byte)0) >= 0)
        {
            throw BuildDecodeFailedException(
                sourceName,
                "File contains NUL bytes without a UTF-16 BOM and appears to be binary.");
        }

        try
        {
            return (StrictUtf8NoBom.GetString(bytes), "utf-8");
        }
        catch (DecoderFallbackException)
        {
            // Fall through to GB18030/GBK decoding for legacy Chinese Windows SQL scripts.
        }

        try
        {
            return (StrictGb18030.GetString(bytes), "gb18030");
        }
        catch (DecoderFallbackException ex)
        {
            throw BuildDecodeFailedException(
                sourceName,
                "File bytes are neither valid UTF-8 nor valid GB18030/GBK.",
                ex);
        }
    }

    private static SqlMcpException BuildDecodeFailedException(
        string? sourceName,
        string detail,
        Exception? inner = null)
    {
        return new SqlMcpException(
            ErrorCodes.SqlParseFailed,
            "Failed to decode local SQL file text.",
            string.IsNullOrWhiteSpace(sourceName) ? detail : $"{sourceName}: {detail}",
            "Save the .sql file as UTF-8 (with or without BOM), GBK/GB18030, or UTF-16 with BOM.",
            inner);
    }
}
