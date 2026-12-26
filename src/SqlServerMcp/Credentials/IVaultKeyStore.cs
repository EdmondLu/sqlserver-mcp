namespace SqlServerMcp.Credentials;

// Buffers are owned and cleared by the caller. Missing keys, invalid lengths,
// locked stores and denied access must all fail without creating a replacement.
internal interface IVaultKeyStore
{
    void Read(Guid keyId, byte[] destination);
    void Create(Guid keyId, byte[] key);
}

internal sealed class PlatformVaultKeyStore : IVaultKeyStore
{
    private static IVaultKeyStore Current =>
        OperatingSystem.IsMacOS() ? new MacKeychainKeyStore() :
        OperatingSystem.IsWindows() ? new WindowsVaultKeyStore() :
        throw new PlatformNotSupportedException();

    public void Read(Guid keyId, byte[] destination) => Current.Read(keyId, destination);
    public void Create(Guid keyId, byte[] key) => Current.Create(keyId, key);
}
