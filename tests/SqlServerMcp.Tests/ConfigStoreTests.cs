using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Management;

namespace SqlServerMcp.Tests;

public sealed class ConfigStoreTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("config-store-");
    private ConfigStore Store => new(Path.Combine(_directory.FullName, "sample.json"));

    public void Dispose() => _directory.Delete(recursive: true);

    [Theory]
    [InlineData("")]
    [InlineData("{\"partial\":")]
    [InlineData("""{"configVersion":2,"connections":{}}""")]
    public void InvalidFileIsNeverTreatedAsMissingEvenWithMatchingRevision(string content)
    {
        var store = Store;
        File.WriteAllText(store.FilePath, content);
        var original = File.ReadAllBytes(store.FilePath);
        var error = Assert.Throws<SqlMcpException>(() => store.Read(allowMissing: true));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        foreach (var revision in new[] { "new", ConfigStore.Revision(original) })
        {
            var save = Assert.Throws<SqlMcpException>(() => store.Save(V4Config.Empty(), revision));
            Assert.Equal(error.Message, save.Message);
            Assert.Equal(original, File.ReadAllBytes(store.FilePath));
        }
    }

    [Fact]
    public void UnixConfigAndLockArePrivateWhenCreated()
    {
        if (OperatingSystem.IsWindows()) return;
        var store = Store;
        store.Save(V4Config.Empty(), "new");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(mode, File.GetUnixFileMode(store.FilePath));
        Assert.Equal(mode, File.GetUnixFileMode(store.FilePath + ".lock"));
    }

    [Fact]
    public async Task BriefWriterContentionWaitsThenRunsOnce()
    {
        var store = Store;
        using var gate = new FileStream(store.FilePath + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(() =>
        {
            started.SetResult();
            store.Exclusive(() => calls++);
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(80);
        Assert.False(writer.IsCompleted);
        gate.Dispose();
        await writer.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void PersistentContentionFailsWithoutWriting()
    {
        var store = Store;
        using var gate = new FileStream(store.FilePath + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var error = Assert.Throws<SqlMcpException>(() => store.Save(V4Config.Empty(), "new"));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        Assert.False(File.Exists(store.FilePath));
    }
}
