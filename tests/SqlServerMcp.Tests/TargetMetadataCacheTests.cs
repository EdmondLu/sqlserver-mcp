using SqlServerMcp.Core;
using SqlServerMcp.Runtime;

namespace SqlServerMcp.Tests;

public sealed class TargetMetadataCacheTests
{
    private sealed record Row(int ObjectId, DateTime ModifyDate = default) : IVersionedModule;

    private sealed class Clock : TimeProvider
    {
        public int Seconds { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Seconds);
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly Clock _clock = new();
    private readonly TargetMetadataCache<Row, Row> _cache;

    public TargetMetadataCacheTests() => _cache = new(_clock);

    private Task<Row[]> Read(bool modules, Func<CancellationToken, Task<Row[]>> load,
        CancellationToken token = default) =>
        modules
            ? _cache.GetModulesAsync(load, _ => throw new InvalidOperationException("Unexpected version check."), token)
            : _cache.GetDependenciesAsync(load, token);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneRefreshServesConcurrentReadersAndCancellingAWaiterDoesNotCancelIt(bool modules)
    {
        var pending = new TaskCompletionSource<Row[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<Row[]> Load(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            return pending.Task.WaitAsync(Timeout, token);
        }

        var first = Read(modules, Load);
        var shared = Read(modules, Load);
        using var stop = new CancellationTokenSource();
        var waiting = Read(modules, Load, stop.Token);
        Assert.Equal(1, calls);
        Assert.False(shared.IsCompleted);
        stop.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Timeout));
        Assert.Equal(stop.Token, error.CancellationToken);

        Row[] result = [new(1)];
        pending.SetResult(result);
        Assert.Same(result, await first);
        Assert.Same(result, await shared);
        Assert.Same(result, await Read(modules, Load));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedOrCancelledRefreshCanBeRetried(bool modules)
    {
        var failure = new InvalidOperationException("Load failed.");
        var failed = Read(modules, _ => Task.FromException<Row[]>(failure));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => failed));

        using var stop = new CancellationTokenSource();
        var pending = new TaskCompletionSource<Row[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = Read(modules, token => pending.Task.WaitAsync(Timeout, token), stop.Token);
        Row[] result = [new(2)];
        var retry = Read(modules, _ => Task.FromResult(result));
        stop.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Timeout));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Same(result, await retry.WaitAsync(Timeout));
        Assert.Same(result, await Read(modules, _ => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearDetachesBothInFlightReadsEvenIfTheyFinishAfterTheReplacement(bool replaceFirst)
    {
        var pending = new TaskCompletionSource<Row[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        Task<Row[]> Load(CancellationToken token)
        {
            Interlocked.Increment(ref started);
            return pending.Task.WaitAsync(Timeout, token);
        }

        var modules = Read(true, Load);
        var edges = Read(false, Load);
        Assert.Equal(2, started);
        Assert.Null(_cache.GetFreshDependencies());
        _cache.Clear();

        Row[] newModules = [new(2)];
        Row[] newEdges = [new(3)];
        async Task CheckNewReads()
        {
            Assert.Same(newModules, await Read(true, _ => Task.FromResult(newModules)).WaitAsync(Timeout));
            Assert.Same(newEdges, await Read(false, _ => Task.FromResult(newEdges)).WaitAsync(Timeout));
        }

        if (replaceFirst) await CheckNewReads();
        Row[] old = [new(1)];
        pending.SetResult(old);
        Assert.Same(old, await modules);
        Assert.Same(old, await edges);
        Assert.Same(replaceFirst ? newEdges : null, _cache.GetFreshDependencies());
        await CheckNewReads();
    }

    [Fact]
    public async Task ClearAlsoDetachesVersionRevalidationAndLeavesOtherTargetsAlone()
    {
        Row[] old = [new(1)];
        await Read(true, _ => Task.FromResult(old));
        _clock.Seconds = 10;
        var pending = new TaskCompletionSource<Dictionary<int, DateTime>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var validating = _cache.GetModulesAsync(_ => throw new InvalidOperationException(),
            token => pending.Task.WaitAsync(Timeout, token), default);
        Assert.False(validating.IsCompleted);
        Row[] other = [new(2)];
        var sibling = new TargetMetadataCache<Row, Row>(_clock);
        await sibling.GetModulesAsync(_ => Task.FromResult(other), _ => throw new InvalidOperationException(), default);
        await sibling.GetDependenciesAsync(_ => Task.FromResult(other), default);
        _cache.Clear();
        pending.SetResult(new() { [1] = default });
        Assert.Same(old, await validating);

        Row[] current = [new(3)];
        Assert.Same(current, await Read(true, _ => Task.FromResult(current)));
        Assert.Same(other, await sibling.GetModulesAsync(_ => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), default));
        Assert.Same(other, sibling.GetFreshDependencies());
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("replaced")]
    [InlineData("added")]
    public async Task ExpiredModulesReuseMatchingVersionsAndReloadOnAnyDifference(string change)
    {
        Row[] original = [new(1, DateTime.UnixEpoch)];
        await Read(true, _ => Task.FromResult(original));
        _clock.Seconds = 9;
        Assert.Same(original, await Read(true, _ => throw new InvalidOperationException()));

        var versions = new Dictionary<int, DateTime> { [1] = DateTime.UnixEpoch };
        var checks = 0;
        Task<Dictionary<int, DateTime>> Versions(CancellationToken token)
        {
            checks++;
            return Task.FromResult(versions);
        }

        _clock.Seconds = 10;
        Assert.Same(original, await _cache.GetModulesAsync(_ => throw new InvalidOperationException(), Versions, default));
        Assert.Equal(1, checks);
        _clock.Seconds = 19;
        Assert.Same(original, await Read(true, _ => throw new InvalidOperationException()));

        if (change == "changed") versions[1] = DateTime.UnixEpoch.AddMinutes(1);
        if (change == "replaced") versions.Remove(1);
        if (change != "changed") versions.Add(2, DateTime.UnixEpoch);
        var changed = versions.Select(pair => new Row(pair.Key, pair.Value)).ToArray();
        _clock.Seconds = 20;
        Assert.Same(changed, await _cache.GetModulesAsync(_ => Task.FromResult(changed), Versions, default));
        Assert.Equal(2, checks);
        Assert.Same(changed, await Read(true, _ => throw new InvalidOperationException()));
    }

    [Fact]
    public async Task FailedValidationDoesNotExtendFreshnessOrDiscardTheOriginalCatalog()
    {
        Row[] original = [new(1)];
        await Read(true, _ => Task.FromResult(original));
        _clock.Seconds = 10;
        var failure = new InvalidOperationException("Version check failed.");
        var failed = _cache.GetModulesAsync(_ => throw new InvalidOperationException(), _ => throw failure, default);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => failed));

        var checks = 0;
        var result = await _cache.GetModulesAsync(_ => throw new InvalidOperationException(), _ =>
        {
            checks++;
            return Task.FromResult(new Dictionary<int, DateTime> { [1] = default });
        }, default);
        Assert.Equal(1, checks);
        Assert.Same(original, result);
    }

    [Fact]
    public async Task DependencyLookupOnlySeesFreshFullScans()
    {
        Assert.Null(_cache.GetFreshDependencies());
        Row[] edges = [new(1)];
        await Read(false, _ => Task.FromResult(edges));
        _clock.Seconds = 9;
        Assert.Same(edges, _cache.GetFreshDependencies());
        Assert.Same(edges, await Read(false, _ => throw new InvalidOperationException()));
        _clock.Seconds = 10;
        Assert.Null(_cache.GetFreshDependencies());
        Row[] current = [new(2)];
        Assert.Same(current, await Read(false, _ => Task.FromResult(current)));
        Assert.Same(current, _cache.GetFreshDependencies());
    }
}
