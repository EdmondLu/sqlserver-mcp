using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Credentials;

// Each record contains three length-prefixed UTF-8 fields (ID, user, password).
// Index slices of the decrypted buffer so listing or changing one credential
// never creates managed password strings for the other entries.
internal sealed class VaultPayload
{
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct Entry(
        ReadOnlyMemory<byte> Record, ReadOnlyMemory<byte> User, ReadOnlyMemory<byte> Password);

    internal VaultPayload(ReadOnlyMemory<byte> data)
    {
        while (!data.IsEmpty)
        {
            var start = data;
            var id = Utf8.GetString(ReadField(ref data).Span);
            var user = ReadField(ref data);
            var password = ReadField(ref data);
            var record = start[..(start.Length - data.Length)];
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(Utf8.GetString(user.Span)) ||
                Utf8.GetCharCount(password.Span) == 0 || !_entries.TryAdd(id, new Entry(record, user, password)))
            {
                throw new InvalidDataException();
            }
        }
    }

    internal string[] ListIds() => _entries.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    internal bool Contains(string id) => _entries.ContainsKey(id);

    internal WindowsCredential Read(string id) =>
        _entries.TryGetValue(id, out var entry)
            ? new WindowsCredential(Utf8.GetString(entry.User.Span), Utf8.GetString(entry.Password.Span))
            : throw CredentialVault.NotFound();

    internal byte[] Change(string id, WindowsCredential? replacement)
    {
        if (!_entries.Remove(id) && replacement is null)
        {
            throw CredentialVault.NotFound();
        }

        var size = _entries.Values.Sum(entry => entry.Record.Length);
        if (replacement is not null)
        {
            size = checked(size + 3 * sizeof(int) + Utf8.GetByteCount(id)
                + Utf8.GetByteCount(replacement.UserName) + Utf8.GetByteCount(replacement.Password));
        }

        if (size > VaultEnvelope.MaxPayloadSize)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "The credential vault size limit was exceeded.");
        }

        var buffer = new byte[size];
        try
        {
            var remaining = buffer.AsSpan();
            foreach (var entry in _entries.Values)
            {
                entry.Record.Span.CopyTo(remaining);
                remaining = remaining[entry.Record.Length..];
            }

            if (replacement is not null)
            {
                WriteField(ref remaining, id);
                WriteField(ref remaining, replacement.UserName);
                WriteField(ref remaining, replacement.Password);
            }

            return buffer;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(buffer);
            throw;
        }
    }

    private static ReadOnlyMemory<byte> ReadField(ref ReadOnlyMemory<byte> data)
    {
        if (!BinaryPrimitives.TryReadInt32LittleEndian(data.Span, out var length)
            || length <= 0 || length > data.Length - sizeof(int))
        {
            throw new InvalidDataException();
        }

        var field = data.Slice(sizeof(int), length);
        data = data[(sizeof(int) + length)..];
        return field;
    }

    private static void WriteField(ref Span<byte> data, string value)
    {
        var length = Utf8.GetBytes(value, data[sizeof(int)..]);
        BinaryPrimitives.WriteInt32LittleEndian(data, length);
        data = data[(sizeof(int) + length)..];
    }
}
