using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Configuration;

internal static class ManagementConflict
{
    internal const string Code = "MANAGEMENT_CONFLICT";
    internal const string Message = "配置或凭据状态已变化，请刷新后核对并重试。";
    internal static SqlMcpException Create() => new(Code, Message);
}

/// <summary>Single file, optimistic revisions, and a cross-process lock for administrative writes.</summary>
internal sealed class ConfigStore(string path)
{
    public string FilePath { get; } = Path.GetFullPath(path);
    public string VaultPath => FilePath + ".vault";
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    internal const int MaxBytes = 4 * 1024 * 1024;

    public (V4Config Config, string Revision) Read(bool allowMissing = false)
    {
        var bytes = ReadBytes(allowMissing);
        return bytes is null ? (V4Config.Empty(), "new") : (V4Config.Parse(bytes), Revision(bytes));
    }

    public static string Revision(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public V4Config ReadExpected(string revision)
    {
        var snapshot = Read(allowMissing: true);
        if (snapshot.Revision != revision) throw ManagementConflict.Create();
        return snapshot.Config;
    }

    // Hot permission revocations must be seen even when a writer preserves length and mtime.
    public byte[]? ReadBytes(bool allowMissing = false)
    {
        try
        {
            using var input = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > MaxBytes) throw V4Config.Invalid("Configuration is too large.");
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw V4Config.Invalid("The configuration changed while reading.");
            return bytes;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            if (allowMissing) return null;
            throw new SqlMcpException(ErrorCodes.ConfigNotFound, "No configuration. Run manage to create one.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw V4Config.Invalid("Cannot read the configuration. Check access and retry.");
        }
    }

    public void Exclusive(Action action)
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath)!;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, PrivateFile | UnixFileMode.UserExecute);
            using var gate = AcquireLock();
            action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw V4Config.Invalid("Configuration is busy or not writable. Refresh and retry.");
        }
    }

    private FileStream AcquireLock()
    {
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return new FileStream(FilePath + ".lock", options);
            }
            // Retry only lock acquisition on sharing violations (Windows, macOS, Linux).
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 35 or 11 &&
                Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(1))
            {
                Thread.Sleep(20);
            }
        }
    }

    public void Save(V4Config config, string revision)
    {
        config.Validate();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(config, V4Config.JsonOptions);
        if (bytes.Length > MaxBytes) throw V4Config.Invalid("Configuration is too large.");
        Exclusive(() =>
        {
            ReadExpected(revision);
            var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
            try
            {
                using (var output = new FileStream(temporary, options))
                {
                    output.Write(bytes);
                    output.Flush(flushToDisk: true);
                }
                File.Move(temporary, FilePath, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        });
    }
}
