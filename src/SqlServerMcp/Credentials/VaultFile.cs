using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Credentials;

internal sealed class VaultFile
{
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly TimeSpan WriterTimeout = TimeSpan.FromSeconds(10);
    private readonly string _path;
    private readonly string _directory;

    internal VaultFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        if (string.IsNullOrEmpty(Path.GetFileName(_path)))
        {
            throw new ArgumentException(nameof(path));
        }

        _directory = Path.GetDirectoryName(_path)!;
    }

    internal bool Exists() => IsRegularFile(_path);

    // File.Exists also returns false for some access failures. Only a genuinely
    // absent file permits initialization. Never follow a vault or lock symlink.
    private static bool IsRegularFile(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            {
                throw new IOException();
            }

            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    // Detect equal-length rotations and restores without decrypting or loading a key.
    // Missing and unreadable vaults must not continue using an old cached login.
    internal string? Revision()
    {
        try
        {
            if (!Exists()) return "missing";
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > VaultEnvelope.MaxFileSize) return null;
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null; // Invalidate the cache. CredentialVault reports the underlying failure on use.
        }
    }

    internal byte[]? Read()
    {
        if (!Exists())
        {
            return null;
        }

        // Keep one handle for both the size check and the read. A racing rename
        // publishes a different file without invalidating this snapshot.
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var length = stream.Length;
        if (length > VaultEnvelope.MaxFileSize)
        {
            throw new InvalidDataException();
        }

        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
        {
            throw new InvalidDataException();
        }

        return bytes;
    }

    internal FileStream AcquireWriter()
    {
        EnsureDirectory();
        // This empty file has a stable identity across vault renames. Deleting it
        // on unlock would let waiters acquire locks on two different files.
        var lockPath = _path + ".lock";
        IsRegularFile(lockPath);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return OpenPrivate(lockPath, FileMode.OpenOrCreate);
            }
            catch (IOException ex) when (IsSharingViolation(ex) && Stopwatch.GetElapsedTime(started) < WriterTimeout)
            {
                Thread.Sleep(20);
            }
        }
    }

    private static bool IsSharingViolation(IOException error) =>
        (error.HResult & 0xffff) is 32 or 35 or 11; // ERROR_SHARING_VIOLATION, EWOULDBLOCK (Darwin, Linux)

    internal void Save(byte[] ciphertext, byte[]? original)
    {
        var temporary = Path.Combine(_directory, $".{Guid.NewGuid():N}.tmp");
        var stream = OpenPrivate(temporary, FileMode.CreateNew);
        try
        {
            using (stream)
            {
                stream.Write(ciphertext);
                stream.Flush(flushToDisk: true);
            }

            // A restore or manual edit may bypass the writer lock while the
            // keychain is authorizing access. Do not replace that newer file.
            if (original is not null && (Read() is not { } latest || !latest.AsSpan().SequenceEqual(original)))
            {
                throw new SqlMcpException(ErrorCodes.CredentialReadFailed,
                    "The credential vault changed during the update. Reopen it and try again.");
            }

            File.Move(temporary, _path, overwrite: original is not null);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private void EnsureDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            using var user = WindowsIdentity.GetCurrent();
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(_directory).Create(security);
        }
        else
        {
            Directory.CreateDirectory(_directory, PrivateFile | UnixFileMode.UserExecute);
        }
    }

    private static FileStream OpenPrivate(string path, FileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            using var user = WindowsIdentity.GetCurrent();
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl, AccessControlType.Allow));
            return new FileInfo(path).Create(mode, FileSystemRights.Read | FileSystemRights.Write,
                FileShare.None, 4096, FileOptions.None, security);
        }

        return new FileStream(path, new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            UnixCreateMode = PrivateFile
        });
    }
}
