using System.Text;
using SqlServerMcp.Configuration;
using SqlServerMcp.Features;
using SqlServerMcp.Features.Validation;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class LocalCompareServiceTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("local-compare-");
    private readonly OfflineReader _reader = new();
    private readonly SqlMetadataService _source;
    private readonly string _path;

    public LocalCompareServiceTests()
    {
        var options = new SqlServerMcpOptions { Server = "offline.invalid", Database = "SampleDb", CredentialTarget = "unused" };
        _source = new SqlMetadataService(options, new SqlConnectionFactory(options, _reader),
            new ReadonlySqlGuard(options), ToolResponse.GetSuccessPayloadLengthBytes);
        _path = Path.Combine(_directory.CreateSubdirectory("嵌套目录").FullName, "指定文件.sql");
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class OfflineReader : IWindowsCredentialReader
    {
        internal int Attempts { get; private set; }
        internal SqlMcpException Failure { get; set; } = new(ErrorCodes.ObjectNotFound, "Synthetic missing target.");

        public WindowsCredential ReadGenericCredential(string target)
        {
            Attempts++;
            throw Failure;
        }
    }

    private Task<object> CompareAsync(string kind, string? diffMode = null, string[]? fields = null,
        CancellationToken cancellationToken = default) =>
        LocalCompareService.CompareFileAsync(_source.LocalComparison, "dbo", "Audit", _path, kind,
            null, diffMode, null, null, true, true, 1, fields, cancellationToken);

    [Theory]
    [InlineData("module", "CREATE PROC dbo.Other AS SELECT 1")]
    [InlineData("module", "SET ANSI_NULLS ON\nGO\nCREATE /* comment */ OR ALTER PROCEDURE [ops].[Audit] AS SELECT 1")]
    [InlineData("module", "ALTER FUNCTION dbo.[审核] () RETURNS INT AS BEGIN RETURN 1 END")]
    [InlineData("module", "CREATE VIEW [OtherDb] /* scope */ .[dbo].[Audit] AS SELECT 1 AS id")]
    [InlineData("module", "CREATE OR ALTER PROC \"OtherDb\".\"dbo\".\"Audit\" AS SELECT 1")]
    [InlineData("module", "ALTER TRIGGER [dbo].[Elsewhere] ON dbo.Audit AFTER UPDATE AS SELECT 1")]
    [InlineData("module", "CREATE PROC dbo.Audit AS SELECT 1\nGO\nCREATE VIEW dbo.Other AS SELECT 2 AS id")]
    [InlineData("module", "CREATE PROCEDURE dbo.Other AS SELECT ???")]
    [InlineData("module", "CREATE TABLE dbo.Audit (id int)")]
    [InlineData("module", "USE OtherDb;\nGO\nCREATE PROC dbo.Audit AS SELECT 1")]
    [InlineData("table", "CREATE OR ALTER VIEW dbo.Audit AS SELECT 1 AS id")]
    [InlineData("table", "CREATE TABLE dbo.[Audit.Archive] (id int)")]
    [InlineData("table", "CREATE TABLE [OtherDb].[dbo].[Audit] (id int)")]
    [InlineData("table", "CREATE TABLE OtherDb..Audit (id int)")]
    [InlineData("table", "CREATE TABLE dbo.Audit (id int); ALTER TABLE OtherDb.dbo.Audit ADD x int")]
    [InlineData("table", "USE OtherDb\nGO\nCREATE TABLE dbo.Audit (id int)")]
    [InlineData("table", "USE [OtherDb]\nCREATE TABLE dbo.Audit (id int)")]
    [InlineData("table", "CREATE TABLE dbo.Audit(id int); USE OtherDb; CREATE INDEX IX ON dbo.Audit(id);")]
    [InlineData("table", "CREATE TABLE dbo.Audit(id int); CREATE INDEX IX ON OtherDb.dbo.Audit(id);")]
    [InlineData("table", "CREATE TABLE dbo.Audit(id int); USE OtherDb; DROP INDEX IX ON dbo.Audit;")]
    [InlineData("table", "CREATE TABLE dbo.Audit(id int); USE OtherDb; EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Text', @level0type=N'SCHEMA', @level0name=N'dbo', @level1type=N'TABLE', @level1name=N'Audit';")]
    public async Task ConflictingDeclarationStopsBeforeLookup(string kind, string sql)
    {
        File.WriteAllText(_path, sql);
        var error = await Assert.ThrowsAsync<SqlMcpException>(() => CompareAsync(kind));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        Assert.Contains("target_conflict", error.Message);
        Assert.Contains("SampleDb.dbo.Audit", error.Detail);
        Assert.Equal(0, _reader.Attempts);
    }

    [Theory]
    [InlineData("USE OtherDb; CREATE INDEX IX ON dbo.Unrelated(id); USE SampleDb; CREATE INDEX IX ON dbo.Audit(id);")]
    [InlineData("USE OtherDb; CREATE INDEX IX ON SampleDb.dbo.Audit(id);")]
    public async Task TableOnlyValidatesOperationsAppliedToTheChosenObject(string sql)
    {
        File.WriteAllText(_path, "CREATE TABLE dbo.Audit(id int); " + sql);
        await CompareAsync("table");
        Assert.Equal(1, _reader.Attempts);
    }

    [Theory]
    [InlineData("module")]
    [InlineData("table")]
    public async Task LocalErrorsKeepExistingCodesAndFileSizeLimit(string kind)
    {
        // A matching filename elsewhere must never rescue a missing exact path.
        File.WriteAllText(Path.Combine(_directory.FullName, "dbo.Audit.sql"), "CREATE PROC dbo.Audit AS SELECT 1");
        var missing = await Assert.ThrowsAsync<SqlMcpException>(() => CompareAsync(kind));
        Assert.Equal(ErrorCodes.LocalMissing, missing.ErrorCode);

        using (var file = File.Create(_path)) file.SetLength(10 * 1024 * 1024 + 1);
        var large = await Assert.ThrowsAsync<SqlMcpException>(() => CompareAsync(kind));
        Assert.Equal(ErrorCodes.ConfigInvalid, large.ErrorCode);
        Assert.Contains("too large", large.Message);

        File.WriteAllBytes(_path, [0xEF, 0xBB, 0xBF, 0xFF]);
        var binary = await Assert.ThrowsAsync<SqlMcpException>(() => CompareAsync(kind));
        Assert.Equal(ErrorCodes.SqlParseFailed, binary.ErrorCode);
        Assert.Equal(0, _reader.Attempts);
    }

    [Fact]
    public async Task ModuleValidatesDiffOptionsAndCancellationBeforeLookup()
    {
        File.WriteAllText(_path, "CREATE PROC dbo.Audit AS SELECT 1");
        var invalid = await Assert.ThrowsAsync<SqlMcpException>(() => CompareAsync("module", "unknown"));
        Assert.Equal(ErrorCodes.ConfigInvalid, invalid.ErrorCode);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CompareAsync("module", cancellationToken: new CancellationToken(true)));
        Assert.Equal(0, _reader.Attempts);
    }

    [Fact]
    public async Task ModuleIgnoresCommentsLiteralsAndBodyAndPropagatesLookupFailure()
    {
        File.WriteAllText(_path, """
            /* CREATE PROC dbo.Other AS SELECT 1 */
            USE SampleDb
            GO
            ALTER PROC dbo.AUDIT AS
            -- CREATE TABLE dbo.Noise (id int)
            CREATE TABLE #tmp (id int);
            SELECT N'ALTER FUNCTION dbo.Other', id FROM OtherDb.dbo.Items;
            """);
        var missing = await Assert.ThrowsAsync<SqlMcpException>(() => CompareAsync("module"));
        Assert.Equal(ErrorCodes.ObjectNotFound, missing.ErrorCode);
        Assert.Equal(1, _reader.Attempts);
    }

    [Theory]
    [InlineData(65001)]
    [InlineData(54936)]
    [InlineData(1200)]
    [InlineData(1201)]
    public async Task ModuleComparesTheCheckedBytesEvenIfTheFileChangesDuringLookup(int codePage)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        const string script = "CREATE OR ALTER PROC [dbo].[审]]核] AS SELECT N'提交'";
        File.WriteAllText(_path, script, Encoding.GetEncoding(codePage));
        var length = new FileInfo(_path).Length;
        var match = await LocalCompareService.CompareModuleAsync("SampleDb", "dbo", "审]核", _path,
            SqlMetadataService.BuildDiffOutputOptions(1, "summary", 1, 0), (schema, name, _) =>
            {
                File.WriteAllText(_path, "CREATE PROC dbo.Other AS SELECT -1");
                return Task.FromResult(new SqlMetadataService.ModuleDefinitionInfo(schema, name, "procedure",
                    "SQL_STORED_PROCEDURE", default, default, true, false, script));
            }, default);

        Assert.Equal("exact_match", match.DifferenceKind);
        Assert.True(match.ExactMatch);
        Assert.Equal(match.Database.Sha256, match.File.Sha256);
        Assert.Equal(_path, match.File.Path);
        Assert.Equal(length, match.File.LengthBytes);
        Assert.Equal("summary", match.Diff.Mode);
    }

    [Fact]
    public async Task MatchingThreePartModuleKeepsDiffLimitsAndOriginalLineNumbers()
    {
        const string header = "CREATE PROC [sampleDb].[dbo].[Audit] AS\n";
        File.WriteAllText(_path, header + "SELECT 10;\nSELECT 2;\nSELECT 30;");
        var result = await LocalCompareService.CompareModuleAsync("SampleDb", "dbo", "Audit", _path,
            SqlMetadataService.BuildDiffOutputOptions(0, "compact", 1, 1), (schema, name, _) =>
                Task.FromResult(new SqlMetadataService.ModuleDefinitionInfo(schema, name, "procedure",
                    "SQL_STORED_PROCEDURE", default, default, true, false,
                    header + "SELECT 1;\nSELECT 2;\nSELECT 3;")), default);

        Assert.False(result.ExactMatch);
        Assert.True(result.Diff.Truncated);
        Assert.Equal(2, result.Diff.TotalHunkCount);
        var hunk = Assert.Single(result.Diff.Hunks);
        Assert.Equal(2, Assert.Single(hunk.FileLines).LineNumber);
        Assert.Equal(2, Assert.Single(hunk.DatabaseLines).LineNumber);
    }

    private sealed class TableReader(Func<string, string, CancellationToken, Task<TableSchemaModel?>> read)
        : ILocalComparisonSource
    {
        public string Database => "SampleDb";
        public Task<SqlMetadataService.ModuleDefinitionInfo> ReadModuleAsync(
            string schema, string name, CancellationToken token) => throw new InvalidOperationException();
        public Task<TableSchemaModel?> TryReadTableAsync(string schema, string name, CancellationToken token) =>
            read(schema, name, token);
    }

    [Theory]
    [InlineData("int", "equivalent", 0)]
    [InlineData("bigint", "definition_mismatch", 1)]
    public async Task ReadsOnlyTheResolvedTableAndComparesTheOriginalFile(string type, string status, int count)
    {
        File.WriteAllText(_path, "CREATE TABLE [SampleDb].[dbo].[Audit] (id int NOT NULL);");
        using var cancellation = new CancellationTokenSource();
        var reads = 0;
        var source = new TableReader((schema, name, token) =>
        {
            reads++;
            Assert.Equal(("dbo", "Audit", cancellation.Token), (schema, name, token));
            File.WriteAllText(_path, "CREATE TABLE dbo.Other (x int);");
            return Task.FromResult<TableSchemaModel?>(new TableSchemaModel(schema, name,
                [new TableColumnSpec(1, "id", type, false, false, false, null, null, null)], [], [], [], [], []));
        });
        var result = Assert.IsType<Dictionary<string, object?>>(await LocalCompareService.CompareFileAsync(
            source, "dbo", "Audit", _path, "table", null, null, null, null, true, false, null, null, cancellation.Token));
        Assert.Equal(1, reads);
        Assert.Equal(status, result["status"]);
        Assert.Equal(count, result["differenceCount"]);
        Assert.Equal("int", Assert.Single(Assert.IsType<TableSchemaModel>(result["local"]).Columns).TypeSignature);
    }

    [Fact]
    public async Task TableLookupDoesNotConvertPermissionFailureToMissingTable()
    {
        File.WriteAllText(_path, "CREATE TABLE dbo.Audit (id int);");
        _reader.Failure = new SqlMcpException(ErrorCodes.SqlServerPermissionRequired, "permission denied");
        Assert.Same(_reader.Failure, await Assert.ThrowsAsync<SqlMcpException>(() => CompareAsync("table")));
        Assert.Equal(1, _reader.Attempts);
    }

    [Fact]
    public void TableAnalysisKeepsMissingCreateDiagnosticsForOtherDeclarations()
    {
        File.WriteAllText(_path, "CREATE TABLE dbo.Other (id int)");
        var parsed = TableScriptAnalyzer.Analyze(File.ReadAllText(_path), "dbo", "Audit");
        var result = Assert.IsType<Dictionary<string, object?>>(SqlMetadataService.BuildTableComparisonResult(
            "dbo", "Audit", new FileInfo(_path), parsed, null, true, false, null, null));
        Assert.Equal("local_invalid", result["status"]);
        var analysis = Assert.IsType<TableScriptAnalysis>(result["analysis"]);
        Assert.Equal("create_table_missing", Assert.Single(analysis.Diagnostics).Category);
        Assert.Equal(0, _reader.Attempts);
    }

    [Fact]
    public async Task TableWithoutACreateReturnsLocalDiagnosticsWithoutLookup()
    {
        File.WriteAllText(_path, "SELECT N'CREATE TABLE dbo.Other (id int)';");
        var result = Assert.IsType<Dictionary<string, object?>>(await CompareAsync("table"));
        Assert.Equal("local_invalid", result["status"]);
        Assert.Equal("inconclusive", result["deploymentState"]);
        Assert.Equal(false, result["equivalent"]);
        var analysis = Assert.IsType<TableScriptAnalysis>(result["analysis"]);
        Assert.Equal("create_table_missing", Assert.Single(analysis.Diagnostics).Category);
        Assert.Equal(0, _reader.Attempts);
    }

    [Fact]
    public async Task TableRetainsStructuralAnalysisAndProjectionForMissingTarget()
    {
        File.WriteAllText(_path, """
            CREATE TABLE dbo.Parent (id int);
            CREATE TABLE [sampleDB].[DBO].[Audit] (id int);
            ALTER TABLE dbo.Audit ADD value1 int;
            ALTER TABLE dbo.Parent ADD detail int;
            """, Encoding.Unicode);
        var result = Assert.IsType<Dictionary<string, object?>>(await CompareAsync("table", fields: ["local"]));
        Assert.Equal("target_missing", result["status"]);
        Assert.Equal("not_deployed", result["deploymentState"]);
        Assert.Equal(_path, result["filePath"]);
        Assert.Equal(512, result["maxTotalTokens"]);
        Assert.Equal(true, result["descriptionsCompared"]);
        Assert.Equal(true, result["detailsIncluded"]);
        Assert.False(result.ContainsKey("diagnostics"));
        var local = Assert.IsType<TableSchemaModel>(result["local"]);
        Assert.Equal(["id", "value1"], local.Columns.Select(column => column.Name));
        Assert.Equal(1, _reader.Attempts);
    }
}
