using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class ConfigTextSearchTests
{
    [Fact]
    public void Analyze_FoldsOrderedAssignmentsAndPreservesColumnReplace()
    {
        var analysis = ConfigPatchAnalyzer.Analyze("""
            DECLARE @Part1 nvarchar(max) = N'SELECT ' + NCHAR(13),
                    @Part2 nvarchar(40) = CONVERT(varchar(40), 2133);
            DECLARE @NewListSql nvarchar(max) = REPLACE(N'initial', NCHAR(13), N'');
            UPDATE dbo.pb_web_form SET list_sql = @NewListSql WHERE no = -1;
            SET @NewListSql = @Part1 + (@Part2 + CHAR(10));
            SET @NewListSql += CAST(N'FROM t' AS nvarchar(max));
            UPDATE dbo.pb_web_form
            SET list_sql = REPLACE(@NewListSql, NCHAR(13), N''),
                list_count_sql = REPLACE(list_count_sql, CHAR(13) + CHAR(10), NCHAR(10))
            WHERE no = 2133;
            """);

        Assert.True(analysis.SyntaxValid);
        Assert.Empty(analysis.Diagnostics);
        Assert.Equal(3, analysis.Patches.Length);
        Assert.Equal("initial", analysis.Patches[0].ExpectedValue);
        Assert.Equal("-1", Assert.Single(analysis.Patches[0].Predicates).Value);
        Assert.Equal("SELECT 2133\nFROM t", analysis.Patches[1].ExpectedValue);
        var replace = analysis.Patches[2];
        Assert.Equal("replace", replace.Operation);
        Assert.Equal("\r\n", replace.OldValue);
        Assert.Equal("\n", replace.NewValue);
    }

    [Theory]
    [InlineData("NCHAR(0)", "\0")]
    [InlineData("NCHAR(65535)", "\uffff")]
    [InlineData("CHAR(255)", "\u00ff")]
    [InlineData("NCHAR(65536)", null)]
    [InlineData("CHAR(256)", null)]
    [InlineData("NCHAR(2147483648)", null)]
    [InlineData("NCHAR(-1)", null)]
    [InlineData("NULL + N'abc'", null)]
    [InlineData("N'x' + NULL", null)]
    [InlineData("REPLACE(N'abc', N'b', NULL)", null)]
    [InlineData("REPLACE(N'aAA', N'A', N'bc')", "abcbc")]
    [InlineData("REPLACE(N'abc', N'', N'x')", "abc")]
    [InlineData("CAST(N'abcd' AS CHAR(2)) + CONVERT(NCHAR(3), 'X')", "abX  ")]
    [InlineData("CONVERT(NVARCHAR(MAX), -12) + CAST('3' AS varchar(max))", "-123")]
    public void Analyze_FoldsStringExpressions(string expression, string? expected)
    {
        var analysis = ConfigPatchAnalyzer.Analyze($"UPDATE dbo.T SET script_text = {expression} WHERE id = 1;");
        Assert.Empty(analysis.Diagnostics);
        Assert.Equal(expected, Assert.Single(analysis.Patches).ExpectedValue);
    }

    [Theory]
    [InlineData("SET @v = GETDATE();")]
    [InlineData("SET @v += @unknown;")]
    [InlineData("SET @v = CONVERT(nvarchar(30), 1, 120);")]
    [InlineData("SET @v = CAST(1 AS int);")]
    [InlineData("SET @v = 1 + 2;")]
    [InlineData("SET @v = dbo.REPLACE('s','s','x');")]
    [InlineData("SELECT @v = some_column FROM dbo.T;")]
    [InlineData("GO")]
    public void Analyze_DoesNotReuseUnknownOrOutOfScopeValues(string statement)
    {
        var analysis = ConfigPatchAnalyzer.Analyze($"""
            DECLARE @v nvarchar(max) = N'initial';
            {statement}
            UPDATE dbo.T SET script_text = @v WHERE id = 1;
            """);

        Assert.True(analysis.SyntaxValid);
        Assert.Empty(analysis.Patches);
        Assert.Contains(analysis.Diagnostics, item => item.Category == "assignment_expression_unsupported");
    }

    [Fact]
    public void Analyze_AppendPropagatesNullAndNewBatchCanRedeclareVariable()
    {
        var analysis = ConfigPatchAnalyzer.Analyze("""
            DECLARE @v nvarchar(max) = N'original';
            SET @v += NULL;
            UPDATE dbo.T SET script_text = @v WHERE id = 1;
            GO
            DECLARE @v nvarchar(max) = N'new';
            SET @v += N' value';
            UPDATE dbo.T SET script_text = @v WHERE id = 2;
            """);

        Assert.Empty(analysis.Diagnostics);
        Assert.Equal(2, analysis.Patches.Length);
        Assert.Null(analysis.Patches[0].ExpectedValue);
        Assert.Equal("new value", analysis.Patches[1].ExpectedValue);
    }

    [Fact]
    public void Analyze_BoundsDepthAndExpansionBeforeAllocating()
    {
        var deep = string.Join(" + ", Enumerable.Repeat("N'a'", 70));
        var doubleValue = string.Concat(Enumerable.Repeat("SET @v += @v;\n", 21));
        var analysis = ConfigPatchAnalyzer.Analyze($"""
            DECLARE @v nvarchar(max) = N'x';
            {doubleValue}
            UPDATE dbo.T SET too_deep = {deep},
                too_large = @v + N'x',
                expanded = REPLACE(@v, N'x', @v),
                at_limit = @v
            WHERE id = 1;
            """);

        Assert.True(analysis.SyntaxValid);
        Assert.Equal(3, analysis.Diagnostics.Count(item => item.Category == "assignment_expression_unsupported"));
        var patch = Assert.Single(analysis.Patches);
        Assert.Equal("at_limit", patch.Column);
        Assert.Equal(2 * 1024 * 1024, patch.ExpectedValue?.Length);
    }

    [Theory]
    [InlineData("COUNT", "deployed")]
    [InlineData("old", "partially_deployed")]
    public async Task VerifyConfigPatchFile_VerifiesBothTextColumnsAndSkipsOnlyMetadata(string countSql, string expectedState)
    {
        const string script = """
            DECLARE @NewListSql nvarchar(max) = REPLACE(N'SELECT' + NCHAR(13) + NCHAR(10), NCHAR(13), N'');
            SET @NewListSql += N'1';
            DECLARE @NewCountSql nvarchar(max) = N'COUNT';
            UPDATE dbo.pb_web_form
            SET update_user = N'yichang',
                list_sql = @NewListSql, list_count_sql = @NewCountSql,
                version_number = version_number + 1, update_time = GETDATE(),
                edited_by = N'user', title = N'label', version_no = 3
            WHERE no = 2133;
            """;
        var reads = new List<string>();
        var json = await VerifyAsync(script, sql =>
        {
            reads.Add(sql);
            return sql.Contains("[list_count_sql]", StringComparison.Ordinal) ? [countSql] : ["SELECT\n1"];
        });

        Assert.Equal(2, reads.Count);
        Assert.All(reads, sql => Assert.Contains("FROM [dbo].[pb_web_form]", sql));
        Assert.Equal(expectedState, json.GetProperty("deploymentState").GetString());
        Assert.Equal(6, json.GetProperty("patchCount").GetInt32());
        Assert.Equal(2, json.GetProperty("verifiedCount").GetInt32());
        var items = json.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(["update_user", "edited_by", "title", "version_no"],
            items.Where(item => item.GetProperty("status").GetString() == "metadata_column_skipped")
                .Select(item => item.GetProperty("column").GetString()));
        var diagnostics = json.GetProperty("diagnostics").EnumerateArray().ToArray();
        Assert.Equal(2, diagnostics.Length);
        Assert.All(diagnostics, item => Assert.Equal("warning", item.GetProperty("severity").GetString()));
    }

    [Theory]
    [InlineData("UPDATE dbo.pb_web_form SET update_user = 'u' WHERE no = 2133;", true)]
    [InlineData("UPDATE DBO.PB_WEB_FORM SET EDITED_BY = 'u' WHERE no = 2133;", true)]
    [InlineData("UPDATE dbo.pb_web_form SET title = 'u' WHERE no = 2133;", true)]
    [InlineData("UPDATE dbo.Other SET update_user = 'u' WHERE no = 2133;", false)]
    [InlineData("UPDATE other.pb_web_form SET update_user = 'u' WHERE no = 2133;", false)]
    [InlineData("UPDATE dbo.pb_web_form SET unconfigured = 'u' WHERE no = 2133;", false)]
    [InlineData("UPDATE dbo.pb_web_form SET disabled_text = 'u' WHERE no = 2133;", false)]
    public async Task VerifyConfigPatchFile_UnverifiedColumnsRemainInconclusive(string statement, bool sameTableAudit)
    {
        var standalone = await VerifyAsync(statement, _ => throw new InvalidOperationException("Unexpected lookup."));
        Assert.Equal("inconclusive", standalone.GetProperty("deploymentState").GetString());
        Assert.Equal("target_not_allowlisted", standalone.GetProperty("items")[0].GetProperty("status").GetString());

        var otherScript = statement + "\nUPDATE dbo.pb_web_form SET list_sql = N'x' WHERE no = 2133;";
        var mixed = await VerifyAsync(otherScript, _ => ["x"]);
        Assert.Equal(sameTableAudit ? "deployed" : "inconclusive", mixed.GetProperty("deploymentState").GetString());
        Assert.Equal(sameTableAudit ? "metadata_column_skipped" : "target_not_allowlisted",
            mixed.GetProperty("items")[0].GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("WHERE no = 2133", "target_row_ambiguous")]
    [InlineData("", "locator_missing")]
    public async Task VerifyConfigPatchFile_RequiresVerifiedTextOnSameTable(string where, string reason)
    {
        var json = await VerifyAsync($"UPDATE dbo.pb_web_form SET list_sql = 'x', edited_by = 'u' {where};", _ => ["x", "x"]);
        Assert.Equal("inconclusive", json.GetProperty("deploymentState").GetString());
        var statuses = json.GetProperty("items").EnumerateArray()
            .ToDictionary(item => item.GetProperty("column").GetString()!, item => item.GetProperty("status").GetString());
        Assert.Equal(reason, statuses["list_sql"]);
        Assert.Equal("target_not_allowlisted", statuses["edited_by"]);
    }

    private static async Task<JsonElement> VerifyAsync(string script, Func<string, List<string?>> read)
    {
        var options = new SqlServerMcpOptions { Server = "localhost", Database = "SampleDb", CredentialTarget = "fake" };
        options.TextSearch.Targets =
        [
            new() { Table = "pb_web_form", TextColumn = "list_sql", KeyColumn = "no" },
            new() { Table = "pb_web_form", TextColumn = "list_count_sql", KeyColumn = "no", UpdatedByColumn = "edited_by", LabelColumns = ["title"] },
            new() { Table = "pb_web_form", TextColumn = "disabled_text", Enabled = false }
        ];
        var factory = new SqlConnectionFactory(options, new RejectCredentials());
        var service = new SqlMetadataService(options, factory, new ReadonlySqlGuard(options));
        var result = await service.VerifyConfigPatchFileAsync("patch.sql", script, "default", false, CancellationToken.None,
            (sql, parameters, _) =>
            {
                Assert.Equal("2133", Assert.Single(parameters).Value);
                return Task.FromResult(read(sql));
            });
        Assert.Equal(0, factory.CredentialReadCount);
        return JsonSerializer.SerializeToElement(result, JsonResponse.Options);
    }

    private sealed class RejectCredentials : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target) => throw new InvalidOperationException("Unexpected credential access.");
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.Sample WHERE Id = 1", "sql")]
    [InlineData("function save() { return true; }", "javascript")]
    [InlineData("{ \"name\": \"sample\" }", "json")]
    [InlineData("<root><item /></root>", "xml")]
    [InlineData("plain text", "text")]
    public void DetectContentKind_ClassifiesCommonConfigText(string text, string expectedKind)
    {
        Assert.Equal(expectedKind, SqlMetadataService.DetectContentKind(text));
    }

    [Fact]
    public void TextSearchTargetOptions_NormalizeLabelColumns()
    {
        var options = new TextSearchOptions
        {
            Targets =
            [
                new TextSearchTargetOptions
                {
                    Table = "Config",
                    TextColumn = "script",
                    LabelColumns = ["page_name", "page_name", " control_name ", ""],
                    ContentKind = " sql "
                }
            ]
        };

        options.Normalize();

        var target = Assert.Single(options.Targets);
        Assert.Equal(["page_name", "control_name"], target.LabelColumns);
        Assert.Equal("sql", target.ContentKind);
    }

    [Fact]
    public void FindTextSearchMatch_PrefersTextThenMetadataColumns()
    {
        var match = SqlMetadataService.FindTextSearchMatch(
            ["reserve"],
            [
                new SqlMetadataService.TextSearchMatchInput("sql_text", "text", "SELECT 1"),
                new SqlMetadataService.TextSearchMatchInput("sql_name", "name", "reserve 保存句柄")
            ]);

        Assert.NotNull(match);
        Assert.Equal("sql_name", match.Column);
        Assert.Equal("name", match.Kind);
        Assert.Equal("reserve", match.Term);
        Assert.Equal(1, match.Start);
    }

    [Fact]
    public void BuildTextSearchSnippet_UsesOneBasedMatchPosition()
    {
        var snippet = SqlMetadataService.BuildTextSearchSnippet(
            "before before reserve after after",
            matchStart: 15,
            matchLength: 7,
            maxLength: 18);

        Assert.Contains("reserve", snippet);
    }

    [Fact]
    public void FindUsableColumn_UsesExistingCandidateColumn()
    {
        var target = new TextSearchTargetOptions
        {
            Schema = "dbo",
            Table = "Config",
            TextColumn = "script"
        };
        var lookup = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["dbo.Config"] = ["id", "script", "usable"]
        };

        Assert.Equal("usable", SqlMetadataService.FindUsableColumn(target, lookup));
    }

    [Fact]
    public void FindUsableColumn_ReturnsNullWhenNoCandidateExists()
    {
        var target = new TextSearchTargetOptions
        {
            Schema = "dbo",
            Table = "Config",
            TextColumn = "script"
        };
        var lookup = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["dbo.Config"] = ["id", "script"]
        };

        Assert.Null(SqlMetadataService.FindUsableColumn(target, lookup));
    }
}
