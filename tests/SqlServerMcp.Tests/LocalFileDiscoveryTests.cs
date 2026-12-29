using System.Text.Json;
using SqlServerMcp.Core;
using SqlServerMcp.Features.Validation;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

public sealed class LocalFileDiscoveryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sql-mcp-discovery-");

    [Fact]
    public void HighestScoreRanksABackupFirstWithoutSelectingIt()
    {
        Add("current/AuditProc.sql");
        var backup = Add("backup/dbo.AuditProc.sql");
        Add("AuditProc_old.sql");

        var discovery = Discover(_root.FullName, "candidates", 3);
        var candidates = discovery.GetProperty("candidates");
        Assert.False(discovery.GetProperty("ambiguous").GetBoolean());
        Assert.Equal(backup, candidates[0].GetProperty("path").GetString());
        Assert.Equal("backup/dbo.AuditProc.sql", candidates[0].GetProperty("relativePath").GetString());
        Assert.Equal(350, candidates[0].GetProperty("score").GetInt32());
        Assert.Contains("schema-qualified file name", Strings(candidates[0], "reasons"));
        Assert.Contains("exact object file name", Strings(candidates[1], "reasons"));
        Assert.Equal("AuditProc_old.sql", candidates[2].GetProperty("fileName").GetString());
    }

    [Fact]
    public void OnlyCandidateCanBeExclusivelyLockedAndTooLargeToCompare()
    {
        var path = Add("过程/审核.SQL");
        using (var file = File.OpenWrite(path))
        {
            file.SetLength(11 * 1024 * 1024);
        }

        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var discovery = Discover(_root.FullName, "candidates", 1, name: "审核");
        var candidate = Assert.Single(discovery.GetProperty("candidates").EnumerateArray());
        Assert.Equal(path, candidate.GetProperty("path").GetString());
        Assert.Equal("过程/审核.SQL", candidate.GetProperty("relativePath").GetString());
        Assert.Equal(locked.Length, candidate.GetProperty("lengthBytes").GetInt64());
        Assert.False(discovery.GetProperty("candidateListTruncated").GetBoolean());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void TiedTopCandidatesRemainAmbiguousWhenDisplayIsTruncated(int maxCandidates)
    {
        Add("b/AuditProc.sql");
        Add("a/AuditProc.sql");

        var discovery = Discover(_root.FullName, "ambiguous", 2, maxCandidates: maxCandidates);
        var candidates = discovery.GetProperty("candidates");
        Assert.Equal(maxCandidates, candidates.GetArrayLength());
        Assert.Equal("a/AuditProc.sql", candidates[0].GetProperty("relativePath").GetString());
        Assert.True(discovery.GetProperty("ambiguous").GetBoolean());
        Assert.Equal(maxCandidates == 1, discovery.GetProperty("candidateListTruncated").GetBoolean());
        Assert.False(discovery.GetProperty("searchTruncated").GetBoolean());
        Assert.All(candidates.EnumerateArray(), candidate =>
        {
            Assert.Equal(200, candidate.GetProperty("score").GetInt32());
            Assert.Contains("exact object file name", Strings(candidate, "reasons"));
        });
        var suggestion = Strings(discovery, "suggestedPatterns")[0];
        Discover(_root.FullName, "candidates", 1, patterns: [suggestion]);
    }

    [Fact]
    public void ProjectExclusionDisambiguatesEightSyntheticDuplicateModules()
    {
        var names = Enumerable.Range(1, 8).Select(index => $"AuditProc{index}").ToArray();
        foreach (var name in names)
        {
            Add($"current/{name}.sql");
            Add($"app/domain2/{name}.sql");
        }

        foreach (var name in names)
        {
            Discover(_root.FullName, "ambiguous", 2, maxCandidates: 1, name: name);
            var filtered = Discover(_root.FullName, "candidates", 1, excludes: ["**/domain2/**"], name: name);
            Assert.Equal($"current/{name}.sql", filtered.GetProperty("candidates")[0].GetProperty("relativePath").GetString());
        }

        Discover(_root.FullName, "no_candidate", 0, name: "OtherProc");
    }

    [Fact]
    public void FiltersAreNormalizedAndAppliedToRootNestedAndChinesePaths()
    {
        Add("AuditProc.sql");
        Add("procedures/AuditProc.sql");
        Add("procedures/old/AuditProc.sql");
        Add("BACKUP/AuditProc.sql");
        Add("本地/备份/AuditProc.sql");
        Add("历史/AuditProc.sql");
        Add(".GIT/AuditProc.sql");
        Add("procedures/node_modules/AuditProc.sql");
        Add("procedures/AuditProc.txt");

        var onlyProcedures = Discover(_root.FullName, "candidates", 1,
            patterns: [@" procedures\*.sql ", "PROCEDURES/*.sql", ""]);
        Assert.Equal(["procedures/*.sql"], Strings(onlyProcedures, "patterns"));
        Assert.Equal("procedures/AuditProc.sql",
            onlyProcedures.GetProperty("candidates")[0].GetProperty("relativePath").GetString());
        Assert.Equal(6, onlyProcedures.GetProperty("scannedFileCount").GetInt32());

        var filtered = Discover(_root.FullName, "ambiguous", 2, patterns: ["AuditPro?.sql"],
            excludes: [@" **\backup\** ", "**/BACKUP/**", "**/备份/**", "**/历史/**", "procedures/old/**", " "]);
        Assert.Equal(["**/backup/**", "**/备份/**", "**/历史/**", "procedures/old/**"], Strings(filtered, "excludePatterns"));
        Assert.Equal(["AuditProc.sql", "procedures/AuditProc.sql"], filtered.GetProperty("candidates").EnumerateArray()
            .Select(item => item.GetProperty("relativePath").GetString()));
    }

    [Fact]
    public void InterleavedAndConcurrentProjectsDoNotInheritFilterRules()
    {
        Add("A/current/AuditProc.sql");
        Add("A/backup/dbo.AuditProc.sql");
        Add("B/domain2/AuditProc.sql");
        var a = Path.Combine(_root.FullName, "A");
        var b = Path.Combine(_root.FullName, "B");
        string[] projectRules = ["**/backup/**", "**/domain2/**", "**/备份/**", "**/历史/**"];

        void CheckA()
        {
            var discovery = Discover(a, "candidates", 1, excludes: projectRules);
            Assert.Equal("current/AuditProc.sql", discovery.GetProperty("candidates")[0].GetProperty("relativePath").GetString());
        }

        void CheckB()
        {
            var discovery = Discover(b, "candidates", 1);
            Assert.Empty(Strings(discovery, "excludePatterns"));
            Assert.Equal("domain2/AuditProc.sql", discovery.GetProperty("candidates")[0].GetProperty("relativePath").GetString());
        }

        CheckA();
        CheckB();
        Discover(b, "no_candidate", 0, excludes: projectRules);
        Discover(b, "candidates", 1, excludes: []);
        Discover(a, "candidates", 2);
        Parallel.Invoke(CheckA, CheckB, CheckA, CheckB);
    }

    [Fact]
    public void RejectsInvalidRootsWithoutFallingBackToWorkingDirectory()
    {
        string[] invalid =
        [
            "", "  ", ".", "../relative", OperatingSystem.IsWindows() ? "/unix/root" : @"C:\repo",
            Path.Combine(_root.FullName, "absent"), Path.Combine(_root.FullName, "bad\0name"), Add("AuditProc.sql")
        ];
        foreach (var root in invalid)
        {
            var error = Assert.Throws<SqlMcpException>(() =>
                LocalFileDiscovery.Discover(root, "dbo", "AuditProc", null, null, null, default));
            Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
            Assert.Contains("root", error.Hint);
        }
    }

    [Fact]
    public void CancellationPrecedesAnyFileSystemAccess()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var error = Assert.Throws<OperationCanceledException>(() => LocalFileDiscovery.Discover(
            Path.Combine(_root.FullName, "absent"), "dbo", "AuditProc", null, null, null, source.Token));
        Assert.Equal(source.Token, error.CancellationToken);
    }

    [Fact]
    public void DirectoryLoopsAndLinkedFilesAreSkippedIncludingAnExplicitLinkedRoot()
    {
        if (OperatingSystem.IsWindows()) return; // Creating links can require elevated privileges.
        var source = Add("other/AuditProc.sql");
        var root = _root.CreateSubdirectory("project").FullName;
        var link = Directory.CreateSymbolicLink(Path.Combine(root, "loop"), root);
        File.CreateSymbolicLink(Path.Combine(root, "AuditProc.sql"), source);

        var skipped = Discover(root, "search_incomplete", 0);
        Assert.Equal(2, skipped.GetProperty("skippedReparsePointCount").GetInt32());
        Assert.Equal(0, skipped.GetProperty("scannedFileCount").GetInt32());
        var linkedRoot = Discover(link.FullName + Path.DirectorySeparatorChar, "search_incomplete", 0);
        Assert.Equal(1, linkedRoot.GetProperty("skippedReparsePointCount").GetInt32());
    }

    [Fact]
    public void UnreadableDirectoryTakesPrecedenceOverEmptyAndAmbiguousResults()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        var blocked = _root.CreateSubdirectory("blocked");
        Add("blocked/AuditProc.sql");
        var original = File.GetUnixFileMode(blocked.FullName);
        try
        {
            File.SetUnixFileMode(blocked.FullName, UnixFileMode.None);
            var empty = Discover(_root.FullName, "search_incomplete", 0);
            Assert.Equal(1, empty.GetProperty("inaccessiblePathCount").GetInt32());
            Assert.False(empty.GetProperty("searchTruncated").GetBoolean());
            Add("a/AuditProc.sql");
            Add("b/AuditProc.sql");
            var partial = Discover(_root.FullName, "search_incomplete", 2);
            Assert.True(partial.GetProperty("ambiguous").GetBoolean());
        }
        finally
        {
            File.SetUnixFileMode(blocked.FullName, original);
        }
    }

    [Fact]
    public void FileScanLimitIsAppliedBeforeFilteringAndIndependentlyOfDisplayLimit()
    {
        for (var index = 0; index < 20_000; index++)
        {
            File.Create(Path.Combine(_root.FullName, $"AuditProc_{index}.sql")).Dispose();
        }

        var complete = Discover(_root.FullName, "no_candidate", 0, excludes: ["*.sql"]);
        Assert.False(complete.GetProperty("searchTruncated").GetBoolean());
        Assert.Equal(20_000, complete.GetProperty("scannedFileCount").GetInt32());

        Add("AuditProc_extra.sql");
        var incomplete = Discover(_root.FullName, "search_incomplete", 0, patterns: ["other/*.sql"], maxCandidates: 1);
        Assert.True(incomplete.GetProperty("searchTruncated").GetBoolean());
        Assert.Equal(20_000, incomplete.GetProperty("scannedFileCount").GetInt32());
        Assert.False(incomplete.GetProperty("candidateListTruncated").GetBoolean());

        var partial = Discover(_root.FullName, "search_incomplete", 20_000, maxCandidates: 1);
        Assert.True(partial.GetProperty("ambiguous").GetBoolean());
        Assert.True(partial.GetProperty("candidateListTruncated").GetBoolean());
        Assert.Single(partial.GetProperty("candidates").EnumerateArray());
    }

    [Fact]
    public void CandidateLimitsOnlyAffectVisibleResults()
    {
        for (var index = 0; index < 51; index++)
        {
            Add($"AuditProc_{index}.sql");
        }

        foreach (var (requested, expected) in new (int?, int)[] { (null, 10), (0, 1), (100, 50) })
        {
            var result = Discover(_root.FullName, "ambiguous", 51, maxCandidates: requested);
            Assert.Equal(expected, result.GetProperty("candidates").GetArrayLength());
            Assert.True(result.GetProperty("candidateListTruncated").GetBoolean());
            Assert.False(result.GetProperty("searchTruncated").GetBoolean());
            Assert.Equal(["**/*.sql"], Strings(result, "patterns"));
        }
    }

    private static JsonElement Discover(string root, string status, int count, string[]? patterns = null,
        string[]? excludes = null, int? maxCandidates = null, string name = "AuditProc")
    {
        var result = JsonSerializer.SerializeToElement(
            LocalFileDiscovery.Discover(root, "dbo", name, patterns, excludes, maxCandidates, default), JsonResponse.Options);
        Assert.Equal("dbo", result.GetProperty("schema").GetString());
        Assert.Equal(name, result.GetProperty("name").GetString());
        Assert.Equal(status, result.GetProperty("status").GetString());
        Assert.False(result.GetProperty("compared").GetBoolean());
        Assert.Equal(count, result.GetProperty("candidateCount").GetInt32());
        Assert.False(result.TryGetProperty("selectedFile", out _));
        Assert.False(result.TryGetProperty("comparison", out _));
        var discovery = result.GetProperty("discovery");
        Assert.Equal(count, discovery.GetProperty("candidateCount").GetInt32());
        Assert.False(discovery.TryGetProperty("selectedCandidate", out _));
        Assert.False(string.IsNullOrWhiteSpace(discovery.GetProperty("hint").GetString()));
        return discovery;
    }

    private static string[] Strings(JsonElement element, string property) =>
        element.GetProperty(property).EnumerateArray().Select(item => item.GetString()!).ToArray();

    private string Add(string relativePath)
    {
        var path = Path.Combine(_root.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Create(path).Dispose();
        return path;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
