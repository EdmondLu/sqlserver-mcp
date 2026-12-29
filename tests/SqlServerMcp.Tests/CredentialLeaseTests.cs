using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Credentials;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Management;
using SqlServerMcp.Mcp;
using SqlServerMcp.Runtime;

namespace SqlServerMcp.Tests;

public sealed class CredentialLeaseTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sql-mcp-lease-");
    public void Dispose() => _directory.Delete(true);

    private sealed class MemoryKeys : IVaultKeyStore
    {
        private readonly Dictionary<Guid, byte[]> _keys = new();
        public void Create(Guid keyId, byte[] key) => _keys.Add(keyId, key.ToArray());
        public void Read(Guid keyId, byte[] destination) => _keys[keyId].CopyTo(destination, 0);
    }

    private sealed class CountingReader(CredentialVault vault) : IWindowsCredentialReader
    {
        public int Reads;
        public WindowsCredential ReadGenericCredential(string target)
        {
            Interlocked.Increment(ref Reads);
            return vault.ReadGenericCredential(target);
        }
    }

    private static void AssertPassword(string connectionString, string expected) =>
        Assert.True(new SqlConnectionStringBuilder(connectionString).Password.Equals(expected, StringComparison.Ordinal),
            "Unexpected credential version.");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RotationPreservesLazySharedCredentialsUntilLastLease(bool prewarm)
    {
        var store = new ConfigStore(Path.Combine(_directory.FullName, "config.json"));
        var vault = new CredentialVault(store.VaultPath, new MemoryKeys());
        var manager = new ManagementService(store, vault);
        manager.SaveConfig(SqlServerRouterTests.Parse(SqlServerRouterTests.Fixture), "new");
        var before = Guid.NewGuid().ToString("N");
        var after = Guid.NewGuid().ToString("N");
        manager.SetCredential("shared", "demo", before);
        var reader = new CountingReader(vault);
        var runtime = new RuntimeCatalog(store, ToolResponse.GetSuccessPayloadLengthBytes, reader);
        using var first = runtime.Acquire();
        using var second = runtime.Acquire();
        var dev = first.Registry.Lookup("dev", "Test").Executor;
        var mirror = second.Registry.Lookup("mirror", "Test").Executor;
        Assert.Equal(0, reader.Reads);
        if (prewarm) AssertPassword(await dev.ReadConnectionStringAsync(default), before);

        manager.SetCredential("shared", "demo", after);
        using var current = runtime.Acquire();
        var currentDev = current.Registry.Lookup("dev", "Test").Executor;
        var currentMirror = current.Registry.Lookup("mirror", "Test").Executor;
        Assert.Equal(prewarm ? 1 : 0, reader.Reads);
        AssertPassword(await currentDev.ReadConnectionStringAsync(default), after);
        AssertPassword(await currentMirror.ReadConnectionStringAsync(default), after);
        Assert.Equal(prewarm ? 2 : 1, reader.Reads);

        // Only dev could have primed the old generation's shared credential.
        var expected = prewarm ? before : after;
        AssertPassword(await dev.ReadConnectionStringAsync(default), expected);
        AssertPassword(await mirror.ReadConnectionStringAsync(default), expected);
        Assert.Equal(2, reader.Reads);
        first.Dispose();
        Assert.Equal(1, second.Registry.CachedCredentialCount);
        Assert.NotNull(dev.CachedUserName);
        Assert.NotNull(mirror.CachedUserName);
        second.Dispose();
        Assert.Equal(0, second.Registry.CachedCredentialCount);
        Assert.Equal(1, current.Registry.CachedCredentialCount);
        Assert.True(dev.CachedUserName is null && mirror.CachedUserName is null);
        Assert.NotNull(currentDev.CachedUserName);
        Assert.NotNull(currentMirror.CachedUserName);
    }
}
