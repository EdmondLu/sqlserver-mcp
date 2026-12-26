using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SqlServerMcp.Credentials;

// Use the local file-based login keychain for a CLI without app-group
// entitlements. Pin both operations to the user's default unlocked keychain,
// not the full search list. No shell, text encoding of keys or global UI changes.
internal sealed class MacKeychainKeyStore : IVaultKeyStore
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Unlocked = 1;
    private static readonly byte[] Service = "SqlServerMcp.Vault"u8.ToArray();

    public void Read(Guid keyId, byte[] destination)
    {
        var account = Encoding.ASCII.GetBytes(keyId.ToString("N"));
        var keychain = OpenUnlockedKeychain();
        try
        {
            if (SecKeychainFindGenericPassword(keychain, (uint)Service.Length, Service,
                (uint)account.Length, account, out var length, out var data, 0) != 0)
            {
                throw new CryptographicException();
            }

            try
            {
                if (data == 0 || length != destination.Length)
                {
                    throw new CryptographicException();
                }

                Marshal.Copy(data, destination, 0, destination.Length);
            }
            finally
            {
                SecKeychainItemFreeContent(0, data);
            }
        }
        finally
        {
            CFRelease(keychain);
        }
    }

    public void Create(Guid keyId, byte[] key)
    {
        var account = Encoding.ASCII.GetBytes(keyId.ToString("N"));
        var keychain = OpenUnlockedKeychain();
        try
        {
            // Add only. A duplicate is an error and must never become an update.
            if (SecKeychainAddGenericPassword(keychain, (uint)Service.Length, Service,
                (uint)account.Length, account, (uint)key.Length, key, 0) != 0)
            {
                throw new CryptographicException();
            }
        }
        finally
        {
            CFRelease(keychain);
        }
    }

    private static nint OpenUnlockedKeychain()
    {
        if (SecKeychainCopyDefault(out var keychain) != 0 || keychain == 0)
        {
            throw new CryptographicException();
        }

        if (SecKeychainGetStatus(keychain, out var status) != 0 || (status & Unlocked) == 0)
        {
            CFRelease(keychain);
            throw new CryptographicException();
        }

        return keychain;
    }

    [DllImport(Security)]
    private static extern int SecKeychainCopyDefault(out nint keychain);

    [DllImport(Security)]
    private static extern int SecKeychainGetStatus(nint keychain, out uint status);

    [DllImport(Security)]
    private static extern int SecKeychainFindGenericPassword(nint keychain, uint serviceLength, byte[] service,
        uint accountLength, byte[] account, out uint length, out nint data, nint item);

    [DllImport(Security)]
    private static extern int SecKeychainAddGenericPassword(nint keychain, uint serviceLength, byte[] service,
        uint accountLength, byte[] account, uint length, byte[] data, nint item);

    [DllImport(Security)]
    private static extern int SecKeychainItemFreeContent(nint attributes, nint data);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(nint value);
}
