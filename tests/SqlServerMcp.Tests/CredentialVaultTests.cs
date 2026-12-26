using System.Collections.Concurrent;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using SqlServerMcp.Credentials;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

public sealed class CredentialVaultTests : IDisposable
{
    private const string Id = "shared-sample";
    private const string User = "example-user-用户";
    private const string Password = "  🔑 example-password\n\"\\\u0000尾 ";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vault-{Guid.NewGuid():N}");
    private readonly MemoryKeyStore _keys = new();
    private string VaultPath => Path.Combine(_root, "sample.vault");
    private CredentialVault Vault => new(VaultPath, _keys);

    [Fact]
    public void MissingVault_ReadsAndRemoveDoNotInitializeAnything()
    {
        var vault = Vault;
        Assert.Empty(vault.ListIds());
        AssertFailure(() => vault.ReadGenericCredential(Id), ErrorCodes.CredentialNotFound);
        AssertFailure(() => vault.Remove(Id), ErrorCodes.CredentialNotFound);
        Assert.False(Directory.Exists(_root));
        Assert.Empty(_keys.Keys);
        Assert.Equal(0, _keys.ReadCount);
    }

    [Fact]
    public void RoundTrip_ReopensAndUpdatesOnlySelectedCredential()
    {
        var first = Vault;
        IWindowsCredentialReader other = Vault;
        first.Set(Id, User, Password);
        Assert.Equal(new WindowsCredential(User, Password), other.ReadGenericCredential(Id.ToUpperInvariant()));
        first.Set("alpha", "demo", "other");
        Assert.Equal(["alpha", Id], Vault.ListIds());
        Vault.Set(Id, "changed", "  ");
        Assert.Equal(new WindowsCredential("changed", "  "), other.ReadGenericCredential(Id));
        Assert.Equal(new WindowsCredential("demo", "other"), first.ReadGenericCredential("alpha"));

        Vault.Remove("ALPHA");
        Assert.Equal([Id], first.ListIds());
        var original = File.ReadAllBytes(VaultPath);
        AssertFailure(() => first.Remove("alpha"), ErrorCodes.CredentialNotFound);
        Assert.Equal(original, File.ReadAllBytes(VaultPath));
        first.Remove(Id);
        Assert.Empty(Vault.ListIds());
        Assert.True(File.Exists(VaultPath));
        AssertFailure(() => other.ReadGenericCredential(Id), ErrorCodes.CredentialNotFound);
        first.Set(Id, User, Password);
        Assert.Single(_keys.Keys);
        Assert.Equal(Password, other.ReadGenericCredential(Id).Password);
    }

    [Fact]
    public void RepeatedWrites_UseFreshNoncesAndNeverPersistPlaintextOrKeys()
    {
        Vault.Set(Id, User, Password);
        var before = File.ReadAllBytes(VaultPath);
        Vault.Set(Id, User, Password);
        var after = File.ReadAllBytes(VaultPath);
        Assert.False(before.AsSpan(24, 12).SequenceEqual(after.AsSpan(24, 12)));

        var key = Assert.Single(_keys.Keys).Value;
        Assert.Equal(32, key.Length);
        foreach (var file in Directory.GetFiles(_root))
        {
            var bytes = File.ReadAllBytes(file);
            Assert.Equal(-1, bytes.AsSpan().IndexOf(key));
            foreach (var value in new[] { Id, User, Password })
            {
                Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(value)));
                Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(value)));
            }
        }

        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
        Assert.All(_keys.CallerBuffers, buffer => Assert.All(buffer, value => Assert.Equal(0, value)));
        var formatted = Vault.ReadGenericCredential(Id).ToString();
        Assert.DoesNotContain(User, formatted);
        Assert.DoesNotContain(Password, formatted);
    }

    [Fact]
    public void FileAndLockArePrivateFromCreationThroughReplacement()
    {
        Vault.Set(Id, User, Password);
        Vault.Set(Id, User, "changed");
        if (OperatingSystem.IsWindows())
        {
            using var current = WindowsIdentity.GetCurrent();
            foreach (var file in Directory.GetFiles(_root))
            {
                var security = new FileInfo(file).GetAccessControl();
                Assert.True(security.AreAccessRulesProtected);
                var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
                Assert.Equal(current.User, Assert.Single(rules.Cast<FileSystemAccessRule>()).IdentityReference);
            }
        }
        else
        {
            const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.Equal(fileMode | UnixFileMode.UserExecute, File.GetUnixFileMode(_root));
            Assert.Equal(fileMode, File.GetUnixFileMode(VaultPath));
            Assert.Equal(fileMode, File.GetUnixFileMode(VaultPath + ".lock"));
        }
    }

    [Fact]
    public void RestoredCopy_ReadUsesOriginalKeyAndDoesNotCreateLockOrRewrite()
    {
        Vault.Set(Id, User, Password);
        var restoredPath = Path.Combine(_root, "restored.vault");
        File.Copy(VaultPath, restoredPath);
        var restored = new CredentialVault(restoredPath, _keys);
        var saved = File.ReadAllBytes(restoredPath);
        Vault.Set(Id, User, "changed");
        Assert.Equal([Id], restored.ListIds());
        Assert.Equal(Password, restored.ReadGenericCredential(Id).Password);
        Assert.Equal(saved, File.ReadAllBytes(restoredPath));
        Assert.False(File.Exists(restoredPath + ".lock"));
        Assert.Single(_keys.Keys);
    }

    [Theory]
    [InlineData("", "user", "sample")]
    [InlineData("  ", "user", "sample")]
    [InlineData("valid", " ", "sample")]
    [InlineData("valid", "user", "")]
    public void InvalidInput_DoesNotInitializeVault(string id, string user, string password)
    {
        AssertFailure(() => Vault.Set(id, user, password), ErrorCodes.ConfigInvalid);
        Assert.False(Directory.Exists(_root));
        Assert.Empty(_keys.Keys);
    }

    [Fact]
    public void InvalidUnicode_IsRejectedInsteadOfSilentlyChangingPassword()
    {
        Vault.Set(Id, User, Password);
        var original = File.ReadAllBytes(VaultPath);
        AssertFailure(() => Vault.Set(Id, User, Password + '\ud800'), ErrorCodes.ConfigInvalid);
        Assert.Equal(original, File.ReadAllBytes(VaultPath));
    }

    [Fact]
    public void LockedOrMissingKey_NeverReinitializesAndRecoveryIsPossible()
    {
        Vault.Set(Id, User, Password);
        var original = File.ReadAllBytes(VaultPath);
        _keys.Locked = true;
        AssertUnreadableWithoutChanges(original);
        _keys.Locked = false;
        var key = Assert.Single(_keys.Keys);
        _keys.Keys.Clear();
        AssertUnreadableWithoutChanges(original);
        Assert.Empty(_keys.Keys);
        _keys.Keys[key.Key] = new byte[32];
        AssertUnreadableWithoutChanges(original);
        Assert.Equal(1, _keys.CreateCount);
        _keys.Keys[key.Key] = key.Value;
        Assert.Equal(Password, Vault.ReadGenericCredential(Id).Password);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FirstSet_LockedStoreOrFailedReadbackNeverPublishesFile(bool locked)
    {
        _keys.Locked = locked;
        _keys.WrongReadback = !locked;
        AssertFailure(() => Vault.Set(Id, User, Password));
        Assert.False(File.Exists(VaultPath));
        Assert.Empty(Vault.ListIds());
        Assert.All(_keys.CallerBuffers, buffer => Assert.All(buffer, value => Assert.Equal(0, value)));
        _keys.Locked = _keys.WrongReadback = false;
        Vault.Set(Id, User, Password);
        Assert.Equal(Password, Vault.ReadGenericCredential(Id).Password);
    }

    [Theory]
    [InlineData(0)]  // signature
    [InlineData(7)]  // version
    [InlineData(8)]  // key reference
    [InlineData(24)] // nonce
    [InlineData(36)] // tag
    [InlineData(52)] // ciphertext
    public void DamagedFile_RejectsAllOperationsWithoutRepair(int offset)
    {
        Vault.Set(Id, User, Password);
        var damaged = File.ReadAllBytes(VaultPath);
        damaged[offset] ^= 0x80;
        File.WriteAllBytes(VaultPath, damaged);
        AssertUnreadableWithoutChanges(damaged);
        Assert.Equal(1, _keys.CreateCount);
    }

    [Fact]
    public void KeyReference_IsAuthenticatedEvenWhenTwoIdsResolveToTheSameKey()
    {
        Vault.Set(Id, User, Password);
        var alias = Guid.NewGuid();
        _keys.Keys[alias] = Assert.Single(_keys.Keys).Value;
        var bytes = File.ReadAllBytes(VaultPath);
        Assert.True(alias.TryWriteBytes(bytes.AsSpan(8, 16)));
        File.WriteAllBytes(VaultPath, bytes);
        AssertUnreadableWithoutChanges(bytes);
    }

    [Fact]
    public void AuthenticatedButMalformedRecords_CannotBePartiallyLoadedOrOverwritten()
    {
        Vault.Set(Id, User, Password);
        var key = Assert.Single(_keys.Keys);
        using var cipher = new VaultEnvelope(key.Key, key.Value);
        var record = new VaultPayload(default).Change(Id, new WindowsCredential(User, Password));
        foreach (var malformed in new[] { record[..^1], [.. record, .. record], [.. record, (byte)0] })
        {
            var bytes = cipher.Encrypt(malformed);
            File.WriteAllBytes(VaultPath, bytes);
            AssertUnreadableWithoutChanges(bytes);
        }
    }

    [Fact]
    public void ExistingEmptyTruncatedOrOversizedFiles_AreNotNewVaults()
    {
        Vault.Set(Id, User, Password);
        var bytes = File.ReadAllBytes(VaultPath);
        foreach (var damaged in new[] { Array.Empty<byte>(), bytes[..8], bytes[..^1], [.. bytes, (byte)0] })
        {
            File.WriteAllBytes(VaultPath, damaged);
            AssertUnreadableWithoutChanges(damaged);
        }

        using (var stream = File.OpenWrite(VaultPath))
        {
            stream.SetLength(VaultEnvelope.MaxFileSize + 1);
        }

        AssertFailure(() => Vault.Set(Id, User, Password));
        Assert.Equal(VaultEnvelope.MaxFileSize + 1, new FileInfo(VaultPath).Length);
        Assert.Equal(1, _keys.CreateCount);
    }

    [Fact]
    public void FailedFirstPublish_PreservesUnexpectedDestinationAndCleansTempFile()
    {
        var other = new CredentialVault(Path.Combine(_root, "other.vault"), _keys);
        other.Set(Id, User, "original");
        var saved = File.ReadAllBytes(Path.Combine(_root, "other.vault"));
        _keys.OnRead = () => File.WriteAllBytes(VaultPath, saved);
        AssertFailure(() => Vault.Set(Id, User, Password));
        _keys.OnRead = null;
        Assert.Equal(saved, File.ReadAllBytes(VaultPath));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
        Assert.Equal("original", Vault.ReadGenericCredential(Id).Password);
    }

    [Fact]
    public void ExternalRestoreDuringUnlock_PreservesRestoredSnapshot()
    {
        Vault.Set(Id, User, "saved");
        var backup = File.ReadAllBytes(VaultPath);
        Vault.Set(Id, User, "current");
        _keys.OnRead = () => File.WriteAllBytes(VaultPath, backup);
        AssertFailure(() => Vault.Set(Id, User, Password));
        _keys.OnRead = null;
        Assert.Equal(backup, File.ReadAllBytes(VaultPath));
        Assert.Equal("saved", Vault.ReadGenericCredential(Id).Password);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public void SymlinksAndDirectories_AreNeverTreatedAsNewVaults()
    {
        Directory.CreateDirectory(VaultPath);
        AssertFailure(() => Vault.Set(Id, User, Password));
        AssertFailure(() => Vault.ListIds());
        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(_root, "link");
            var target = Path.Combine(_root, "missing");
            File.CreateSymbolicLink(link, target);
            var vault = new CredentialVault(link, _keys);
            AssertFailure(() => vault.ListIds());
            AssertFailure(() => vault.Set(Id, User, Password));
            Assert.NotNull(new FileInfo(link).LinkTarget);
            Assert.False(File.Exists(target));
        }

        Assert.Empty(_keys.Keys);
    }

    [Fact]
    public void ReadWhileWriterHoldsLock_SeesLastPublishedSnapshot()
    {
        Vault.Set(Id, User, "before");
        WindowsCredential? observed = null;
        _keys.OnRead = () =>
        {
            _keys.OnRead = null;
            observed = Vault.ReadGenericCredential(Id);
        };
        Vault.Set(Id, User, "after");
        Assert.Equal("before", observed?.Password);
        Assert.Equal("after", Vault.ReadGenericCredential(Id).Password);
    }

    [Fact]
    public void ConcurrentWriters_InitializeOnceAndPreserveIndependentChanges()
    {
        const int count = 16;
        var options = new ParallelOptions { MaxDegreeOfParallelism = 8 };
        Parallel.For(0, count, options, i =>
        {
            var id = $"sample-{i}";
            var vault = Vault;
            vault.Set(id, User, $"value-{i}");
            Assert.Contains(id, Vault.ListIds());
            Assert.Equal($"value-{i}", vault.ReadGenericCredential(id).Password);
        });
        Assert.Equal(count, Vault.ListIds().Count);
        Parallel.For(0, count, options, i =>
        {
            if (i % 2 == 0)
            {
                Vault.Remove($"sample-{i}");
            }
            else
            {
                Vault.Set($"sample-{i}", User, $"changed-{i}");
            }
        });
        Assert.Equal(count / 2, Vault.ListIds().Count);
        for (var i = 1; i < count; i += 2)
        {
            Assert.Equal($"changed-{i}", Vault.ReadGenericCredential($"sample-{i}").Password);
        }
        Assert.Equal(1, _keys.CreateCount);
    }

    private void AssertUnreadableWithoutChanges(byte[] bytes)
    {
        AssertFailure(() => Vault.ListIds());
        AssertFailure(() => Vault.ReadGenericCredential(Id));
        AssertFailure(() => Vault.Set("another", User, Password));
        AssertFailure(() => Vault.Remove(Id));
        Assert.Equal(bytes, File.ReadAllBytes(VaultPath));
    }

    private void AssertFailure(Action action, string code = ErrorCodes.CredentialReadFailed)
    {
        var error = Assert.Throws<SqlMcpException>(action);
        Assert.Equal(code, error.ErrorCode);
        Assert.Null(error.InnerException);
        var details = $"{error}\n{error.Detail}\n{error.Hint}";
        foreach (var text in new[] { Id, User, Password, _root })
        {
            Assert.DoesNotContain(text, details);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class MemoryKeyStore : IVaultKeyStore
    {
        internal ConcurrentDictionary<Guid, byte[]> Keys { get; } = new();
        internal ConcurrentBag<byte[]> CallerBuffers { get; } = [];
        internal bool Locked { get; set; }
        internal bool WrongReadback { get; set; }
        internal Action? OnRead { get; set; }
        internal int ReadCount;
        internal int CreateCount;

        public void Read(Guid keyId, byte[] destination)
        {
            Interlocked.Increment(ref ReadCount);
            CallerBuffers.Add(destination);
            if (Locked || !Keys.TryGetValue(keyId, out var key))
            {
                throw new InvalidOperationException(Password);
            }
            key.CopyTo(destination, 0);
            if (WrongReadback)
            {
                destination[0] ^= 1;
            }
            OnRead?.Invoke();
        }

        public void Create(Guid keyId, byte[] key)
        {
            Interlocked.Increment(ref CreateCount);
            CallerBuffers.Add(key);
            if (Locked || !Keys.TryAdd(keyId, key.ToArray()))
            {
                throw new InvalidOperationException(Password);
            }
        }
    }
}
