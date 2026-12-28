using System.Security.Cryptography;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Credentials;

/// <summary>Per-user encrypted credentials. Each operation opens a fresh snapshot.</summary>
public sealed class CredentialVault : IWindowsCredentialReader
{
    private readonly VaultFile _file;
    private readonly IVaultKeyStore _keys;

    public CredentialVault(string vaultPath)
        : this(vaultPath, new PlatformVaultKeyStore())
    {
    }

    internal CredentialVault(string vaultPath, IVaultKeyStore keyStore)
    {
        _keys = keyStore ?? throw new ArgumentNullException(nameof(keyStore));
        _file = Protect(() => new VaultFile(vaultPath));
    }

    public WindowsCredential ReadGenericCredential(string target) => Protect(() =>
    {
        ValidateId(target);
        using var vault = Open(_file.Read());
        return vault?.Payload.Read(target) ?? throw NotFound();
    });

    public IReadOnlyList<string> ListIds() => ListSnapshot().Ids;

    // Same representation as VaultFile.Revision(), using the exact envelope we opened.
    private static string Revision(byte[]? envelope) =>
        envelope is null ? "missing" : Convert.ToHexString(SHA256.HashData(envelope));

    internal (IReadOnlyList<string> Ids, string Revision) ListSnapshot() => Protect(() =>
    {
        var original = _file.Read();
        using var vault = Open(original);
        return (vault?.Payload.ListIds() ?? [], Revision(original));
    });

    public void Set(string id, string userName, string password) =>
        Update(id, new WindowsCredential(userName, password));

    public void Remove(string id) => Update(id, null);

    internal void Update(string id, WindowsCredential? replacement, Action<string, bool>? check = null) => Protect(() =>
    {
        ValidateId(id);
        if (replacement is not null &&
            (string.IsNullOrWhiteSpace(replacement.UserName) || string.IsNullOrEmpty(replacement.Password)))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "A credential requires a user name and password.");
        }

        if (check is null && replacement is null && !_file.Exists())
        {
            throw NotFound();
        }

        // Lock the entire read/modify/rename sequence, including first-time key creation.
        using var writer = _file.AcquireWriter();
        var original = _file.Read();
        using var current = Open(original);
        var payload = current?.Payload ?? new VaultPayload(default);
        check?.Invoke(Revision(original), payload.Contains(id));
        var plaintext = payload.Change(id, replacement);
        try
        {
            using var created = current is null ? Unlock(Guid.NewGuid(), create: true) : null;
            var envelope = (current ?? created!).Encrypt(plaintext);
            _file.Save(envelope, original);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        return true;
    });

    private VaultEnvelope? Open(byte[]? bytes)
    {
        if (bytes is null)
        {
            return null;
        }

        var vault = Unlock(VaultEnvelope.ReadKeyId(bytes), create: false);
        try
        {
            vault.Decrypt(bytes);
            return vault;
        }
        catch
        {
            vault.Dispose();
            throw;
        }
    }

    private VaultEnvelope Unlock(Guid keyId, bool create)
    {
        var key = new byte[32];
        try
        {
            if (create)
            {
                // An interrupted initialization may leave an unreferenced key. Never
                // update or delete an existing key, even when restoring an old file.
                var fresh = RandomNumberGenerator.GetBytes(key.Length);
                try
                {
                    _keys.Create(keyId, fresh);
                    _keys.Read(keyId, key);
                    if (!CryptographicOperations.FixedTimeEquals(fresh, key))
                    {
                        throw new CryptographicException();
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(fresh);
                }
            }
            else
            {
                _keys.Read(keyId, key);
            }

            return new VaultEnvelope(keyId, key);
        }
        catch (Exception)
        {
            // Native errors and even exception chains may contain sensitive input.
            throw new SqlMcpException(ErrorCodes.CredentialReadFailed,
                "The vault key is missing or unavailable.",
                hint: "Unlock the local credential store or restore access to the original key.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "A credential ID is required.");
        }
    }

    internal static SqlMcpException NotFound() =>
        new(ErrorCodes.CredentialNotFound, "The requested credential was not found.");

    private static T Protect<T>(Func<T> operation)
    {
        try
        {
            return operation();
        }
        catch (SqlMcpException)
        {
            throw;
        }
        catch (System.Text.EncoderFallbackException)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Credential fields must contain valid Unicode.");
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException or EndOfStreamException
            or System.Text.DecoderFallbackException)
        {
            throw new SqlMcpException(ErrorCodes.CredentialReadFailed,
                "The credential vault is damaged, unsupported or could not be authenticated.",
                hint: "Check the vault and its original key before restoring from a trusted backup.");
        }
        catch (Exception)
        {
            throw new SqlMcpException(ErrorCodes.CredentialReadFailed,
                "Cannot access the credential vault.",
                hint: "Check the vault path, permissions, available space and concurrent writers.");
        }
    }
}
