using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Features;
using SqlServerMcp.Features.Validation;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Runtime;
using SqlServerMcp.Sql;
using Module = SqlServerMcp.Sql.ModuleDefinitionInfo;

namespace SqlServerMcp.Tests;

public sealed class ModuleCompareServiceTests
{
    private sealed class Reader(IModuleComparisonSource target,
        Func<IModuleComparisonSource, string, string, CancellationToken, Task<Module>> read) : IModuleComparisonSource
    {
        private IModuleComparisonSource Target { get; } = target;
        public string ConnectionName => Target.ConnectionName;
        public string Server => Target.Server;
        public (string Database, string Schema, string Name) ResolveObject(string schema, string name) =>
            Target.ResolveObject(schema, name);
        public bool IsSameTarget(IModuleComparisonSource other) =>
            other is Reader reader && Target.IsSameTarget(reader.Target);
        public Task<Module> ReadModuleAsync(string schema, string name, CancellationToken token) =>
            read(Target, schema, name, token);
        public void EnsureResultBudget(object result) => Target.EnsureResultBudget(result);
    }

    internal static Task<object> CompareWithReaderAsync(IModuleComparisonSource left, IModuleComparisonSource right,
        string schema, string name, string otherSchema, string otherName,
        bool ignoreDeclaredName, string? diffMode, int? maxHunks, int? maxDiffLinesPerSide,
        CancellationToken cancellationToken,
        Func<IModuleComparisonSource, string, string, CancellationToken, Task<Module>> read) =>
        ModuleCompareService.CompareAsync(new Reader(left, read), new Reader(right, read), schema, name,
            otherSchema, otherName, ignoreDeclaredName, diffMode, maxHunks, maxDiffLinesPerSide, cancellationToken);

    private static Module Definition(string schema, string name, string text) =>
        new(schema, name, "procedure", "SQL_STORED_PROCEDURE", DateTime.UnixEpoch, DateTime.UnixEpoch, true, false, text);

    [Theory]
    [InlineData("dbo", "History.dbo.P", "dbo", "Q", null, "Conflicting database parameter 'Test'")]
    [InlineData("dbo", "P", "dbo", "Test.dbo.Q", null, "Conflicting database parameter 'History'")]
    [InlineData("dbo", "P", "[Test].[dbo]", "Q", null, "Conflicting database parameter 'History'")]
    [InlineData("dbo", "P", "sales", "audit.Q", null, "Conflicting schema parameter 'sales'")]
    [InlineData("dbo", "", "dbo", "[Q", "bad", "Malformed bracketed identifier")]
    [InlineData("dbo", "", "dbo", "Q", "bad", "name must be")]
    [InlineData("a\0b", "P", "dbo", "Q", null, "schema must be")]
    [InlineData("dbo", "P", "a\0b", "Q", null, "otherSchema must be")]
    [InlineData("dbo", "P", "dbo", "[]", "bad", "otherName must be")]
    [InlineData("dbo", "P", "dbo", "Q", "bad", "Invalid diffMode.")]
    public async Task PreflightsBothTargetsAndOptionsBeforeOpeningEitherReader(
        string schema, string name, string otherSchema, string otherName, string? mode, string message)
    {
        var credentials = new SqlServerRouterTests.Credentials();
        var registry = SqlServerRouterTests.Router(credentials);
        var left = registry.Lookup("dev", "Test");
        var right = registry.Lookup("dev", "History");
        var error = await Assert.ThrowsAsync<SqlMcpException>(() => ModuleCompareService.CompareAsync(
            left, right, schema, name, otherSchema, otherName, true, mode, null, null, default));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        Assert.StartsWith(message, error.Message);
        Assert.False(left.HasServices);
        Assert.False(right.HasServices);
        Assert.Equal(0, credentials.Reads);
    }

    [Theory]
    [InlineData("dev", "Test", "dbo", "ReviewA", 1)]
    [InlineData("dev", "Test", "dbo", "reviewa", 2)]
    [InlineData("dev", "Test", "DBO", "ReviewA", 2)]
    [InlineData("dev", "Test", "DBO", "reviewa", 2)]
    [InlineData("dev", "Test", "dbo", "ReviewB", 2)]
    [InlineData("dev", "Test", "sales", "ReviewA", 2)]
    [InlineData("dev", "History", "dbo", "ReviewA", 2)]
    [InlineData("mirror", "Test", "dbo", "ReviewA", 2)]
    public async Task ReusesOnlyTheSameTargetAndExactResolvedObject(
        string connection, string database, string schema, string name, int expectedReads)
    {
        var registry = SqlServerRouterTests.Router();
        var left = registry.Lookup("dev", "Test");
        var right = registry.Lookup(connection, database);
        var reads = new List<(IModuleComparisonSource, string, string)>();
        var result = await CompareWithReaderAsync(left, right,
            "dbo", "[test].[dbo].[ReviewA]", schema, name, true, null, null, null, default, (target, s, n, _) =>
            {
                reads.Add((target, s, n));
                return Task.FromResult(Definition(s, n, $"CREATE PROC {s}.{n} AS SELECT {reads.Count};"));
            });
        Assert.Equal(expectedReads, reads.Count);
        Assert.Equal((left, "dbo", "ReviewA"), reads[0]);
        if (expectedReads == 2) Assert.Equal((right, schema, name), reads[1]);
        var json = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
        var comparison = json.GetProperty("comparison");
        Assert.Equal(expectedReads == 1, comparison.GetProperty("exactMatch").GetBoolean());
        Assert.Equal(expectedReads == 1, comparison.GetProperty("tokenMatch").GetBoolean());
        Assert.Equal(expectedReads == 1, json.GetProperty("diff").GetProperty("totalHunkCount").GetInt32() == 0);
        Assert.Equal(database, json.GetProperty("right").GetProperty("database").GetString());
        Assert.Equal(connection, json.GetProperty("right").GetProperty("connection").GetString());
    }

    [Fact]
    public void SeparatesIdenticallyNamedTargetsFromDifferentSnapshotsWithoutMaterializingMetadata()
    {
        var first = SqlServerRouterTests.Router().Lookup("dev", "Test");
        var next = SqlServerRouterTests.Router().Lookup("dev", "Test");
        Assert.True(first.IsSameTarget(first));
        Assert.False(first.IsSameTarget(next));
        Assert.False(first.HasServices);
        Assert.False(next.HasServices);
    }

    [Fact]
    public async Task WaitsForLeftAndDiffsOriginalLinesEvenWhenIgnoringTheDeclaration()
    {
        var registry = SqlServerRouterTests.Router();
        var left = registry.Lookup("dev", "Test");
        var right = registry.Lookup("live", "History");
        using var cancellation = new CancellationTokenSource();
        var first = new TaskCompletionSource<Module>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<(IModuleComparisonSource, string, string)>();
        const string source = "CREATE PROC [sales].[A.B]\nAS SELECT 1;";
        const string other = "CREATE PROC [sales].[Q]]R]\nAS SELECT 1;";
        var comparison = CompareWithReaderAsync(left, right,
            "dbo", "[Test].[sales].[A.B]", "[History].[sales]", "[Q]]R]", true, " FULL ", null, null,
            cancellation.Token, (target, schema, name, ct) =>
            {
                Assert.Equal(cancellation.Token, ct);
                calls.Add((target, schema, name));
                return target == left ? first.Task : Task.FromResult(Definition(schema, name, other));
            });
        Assert.Equal((left, "sales", "A.B"), Assert.Single(calls));
        first.SetResult(Definition("sales", "A.B", source));
        var json = JsonSerializer.SerializeToElement(await comparison, JsonResponse.Options);
        Assert.Equal((right, "sales", "Q]R"), calls[1]);
        Assert.True(json.GetProperty("comparison").GetProperty("tokenMatch").GetBoolean());
        Assert.False(json.GetProperty("comparison").GetProperty("exactMatch").GetBoolean());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source))),
            json.GetProperty("left").GetProperty("sha256").GetString());
        var diff = json.GetProperty("diff");
        Assert.Equal("full", diff.GetProperty("mode").GetString());
        var hunk = Assert.Single(diff.GetProperty("hunks").EnumerateArray());
        Assert.Equal("CREATE PROC [sales].[A.B]", hunk.GetProperty("leftLines")[0].GetProperty("text").GetString());
        Assert.Equal("CREATE PROC [sales].[Q]]R]", hunk.GetProperty("rightLines")[0].GetProperty("text").GetString());
    }

    [Theory]
    [InlineData(null, 1, 1, true)]
    [InlineData("summary", 100, 0, false)]
    [InlineData("full", -1, 0, false)]
    public async Task HonorsModeAndClampsHunkAndLineLimits(string? mode, int lineLimit, int lineCount, bool linesTruncated)
    {
        var target = SqlServerRouterTests.Router().Lookup("dev", "Test");
        var result = await CompareWithReaderAsync(
            target, target, "dbo", "A", "dbo", "B",
            false, mode, 0, lineLimit, default, (_, schema, name, _) => Task.FromResult(Definition(schema, name,
                $"CREATE PROC dbo.{name} AS\nSELECT 1;\nSELECT '{name}';")));
        var diff = JsonSerializer.SerializeToElement(result, JsonResponse.Options).GetProperty("diff");
        Assert.Equal(mode ?? "compact", diff.GetProperty("mode").GetString());
        Assert.True(diff.GetProperty("truncated").GetBoolean());
        Assert.Equal(2, diff.GetProperty("totalHunkCount").GetInt32());
        Assert.Equal(1, diff.GetProperty("omittedHunkCount").GetInt32());
        var hunk = Assert.Single(diff.GetProperty("hunks").EnumerateArray());
        Assert.Equal(linesTruncated, hunk.GetProperty("leftLinesTruncated").GetBoolean());
        Assert.Equal(lineCount, hunk.GetProperty("rightLines").GetArrayLength());
    }

    [Fact]
    public async Task PropagatesReadErrorsAndCancellationWithoutStartingTheRightRead()
    {
        var target = SqlServerRouterTests.Router().Lookup("dev", "Test");
        var failure = ModuleOutline.BuildModuleDefinitionUnavailableException("dbo", "P", false, false);
        using var cancellation = new CancellationTokenSource();
        var reads = 0;
        Task<object> Compare(CancellationToken token) => CompareWithReaderAsync(
            target, target, "dbo", "P", "dbo", "Q", false, null, null, null, token, (_, _, _, ct) =>
            {
                reads++;
                if (ct.CanBeCanceled) cancellation.Cancel();
                ct.ThrowIfCancellationRequested();
                throw failure;
            });
        Assert.Same(failure, await Assert.ThrowsAsync<SqlMcpException>(() => Compare(default)));
        Assert.Equal(1, reads);
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Compare(cancellation.Token));
        Assert.Equal(cancellation.Token, canceled.CancellationToken);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task ChecksTheDefinitionLimitBeforeParsing()
    {
        var target = SqlServerRouterTests.Router().Lookup("dev", "Test");
        var oversized = new string('x', 5 * 1024 * 1024 + 1);
        var error = await Assert.ThrowsAsync<SqlMcpException>(() => CompareWithReaderAsync(
            target, target, "dbo", "P", "dbo", "Q", true, null, null, null, default,
            (_, schema, name, _) => Task.FromResult(Definition(schema, name, name == "P" ? "SELECT 1" : oversized))));
        Assert.Equal(ErrorCodes.ResultTooLarge, error.ErrorCode);
        Assert.Equal("Module definition exceeds the comparison size limit.", error.Message);
    }

    [Fact]
    public async Task BudgetsTheSerializedResponseIncludingBothCopiesInDualMode()
    {
        static TargetRuntime Target(string format) => new(
            TestTarget.Create("Test", "dev", limits: new() { MaxResultMb = 1 }, format: format),
            new SqlServerRouterTests.Credentials(), ToolResponse.GetSuccessPayloadLengthBytes);
        var padding = new string('x', 270_000);
        Task<object> Compare(TargetRuntime target) => CompareWithReaderAsync(
            target, target, "dbo", "P", "dbo", "Q",
            false, null, null, null, default, (_, schema, name, _) =>
                Task.FromResult(Definition(schema, name, $"CREATE PROC dbo.{name} AS SELECT 1; --{padding}")));
        await Compare(Target(ResponseOptions.ContentJson));
        var error = await Assert.ThrowsAsync<SqlMcpException>(() => Compare(Target(ResponseOptions.Dual)));
        Assert.Equal(ErrorCodes.ResultTooLarge, error.ErrorCode);
        Assert.Equal("Serialized query response exceeded maxResultMb.", error.Message);
    }
}
