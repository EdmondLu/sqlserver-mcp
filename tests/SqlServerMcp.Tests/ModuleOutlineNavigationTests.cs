using System.Text.Json;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class ModuleOutlineNavigationTests
{
    private static JsonElement Outline(string sql) =>
        JsonSerializer.SerializeToElement(SqlMetadataService.BuildModuleOutline(
            new("dbo", "Sample", "procedure", "SQL_STORED_PROCEDURE", default, default, true, false, sql)),
            JsonResponse.Options).GetProperty("outline");

    private static (string Name, int Line)[] References(JsonElement outline) =>
        outline.GetProperty("staticObjectReferences").EnumerateArray()
            .Select(r => (r.GetProperty("name").GetString()!, r.GetProperty("line").GetInt32())).ToArray();

    [Fact]
    public void StaticNamesKeepOriginalLinesAndRespectStatementScope()
    {
        var outline = Outline("""
            CREATE PROC dbo.Sample AS
            DECLARE @rows TABLE (id int);
            SELECT * INTO #t FROM @rows;
            WITH src AS (SELECT * FROM [sales].[Items]),
                 data AS (SELECT * FROM src JOIN dbo.src AS s ON s.id = src.id)
            SELECT * FROM data JOIN #t AS t ON t.id = data.id;
            SELECT * FROM src;
            SELECT * FROM sales.Items;
            INSERT INTO [archive].[Item.Log] SELECT * FROM [Lab].[report].[vItems];
            SELECT * INTO dbo.CopyItems FROM Lab..Other;
            """.ReplaceLineEndings("\r\n"));

        Assert.Equal("static_only", outline.GetProperty("analysisStatus").GetString());
        Assert.Equal([("sales.Items", 4), ("dbo.src", 5), ("src", 7), ("archive.[Item.Log]", 9),
            ("Lab.report.vItems", 9), ("dbo.CopyItems", 10), ("Lab..Other", 10)], References(outline));
        Assert.Empty(outline.GetProperty("truncatedSections").EnumerateArray());
    }

    [Fact]
    public void TriggerPseudoTablesAreScopedAndCaseDistinctSourcesAreRetained()
    {
        var trigger = Outline("""
            CREATE TRIGGER dbo.Sample ON dbo.Orders AFTER UPDATE AS
            SELECT * FROM inserted i JOIN DELETED d ON i.id = d.id;
            SELECT * FROM dbo.inserted;
            SELECT * FROM dbo.Items JOIN dbo.items AS other ON other.id = 1;
            """);
        Assert.Equal([("dbo.inserted", 3), ("dbo.Items", 4), ("dbo.items", 4)], References(trigger));
        Assert.Equal([("deleted", 1)], References(Outline("CREATE PROC dbo.Sample AS SELECT * FROM deleted;")));
    }

    [Fact]
    public void NavigationUsesSourceOrderEvenWhenTheVisitorReachesTheOuterQueryFirst()
    {
        var outline = Outline("""
            CREATE PROC dbo.Sample AS
            WITH c AS (SELECT * FROM dbo.Shared JOIN dbo.FirstSource AS f ON f.id = 1)
            SELECT * FROM dbo.Shared AS s JOIN c ON c.id = s.id;
            """);

        Assert.Equal([("dbo.Shared", 2), ("dbo.FirstSource", 2)], References(outline));
    }

    [Fact]
    public void JoinedWritesExcludeOnlyOuterTargetAliases()
    {
        var outline = Outline("""
            CREATE PROC dbo.Sample AS
            UPDATE t SET id = s.id
            FROM dbo.Inbox AS t JOIN dbo.SourceRows AS s ON s.id = t.id;
            DELETE d FROM (SELECT id FROM dbo.Expired) AS d;
            UPDATE Pending SET id = 1 FROM (SELECT id FROM dbo.Queue AS Pending) AS q;
            DELETE FROM dbo.Stale;
            SELECT * FROM t;
            """);

        Assert.Equal([("dbo.Inbox", 3), ("dbo.SourceRows", 3), ("dbo.Expired", 4),
            ("Pending", 5), ("dbo.Queue", 5), ("dbo.Stale", 6), ("t", 7)], References(outline));
    }

    [Theory]
    [InlineData("EXEC(N'SELECT * FROM dbo.Hidden');")]
    [InlineData("EXEC @proc;")]
    [InlineData("EXEC sys.sp_executesql N'SELECT * FROM dbo.Hidden';")]
    [InlineData("SELECT * FROM OPENQUERY([Remote], 'SELECT * FROM dbo.Hidden');")]
    [InlineData("SELECT * FROM OPENROWSET('Example', 'Example', 'SELECT * FROM dbo.Hidden') AS r;")]
    public void DynamicStatementsLeaveStaticHintsWithoutEchoingExpressions(string statement)
    {
        var outline = Outline("CREATE PROC dbo.Sample @proc sysname = N'Hidden' AS\n"
            + "EXEC dbo.Known N'Hidden';\n" + statement + "\n"
            + "SELECT N'FROM dbo.Hidden' FROM dbo.Visible; -- FROM dbo.Hidden");

        Assert.Equal("partial_dynamic_sql", outline.GetProperty("analysisStatus").GetString());
        Assert.Equal(3, outline.GetProperty("firstDynamicSqlLine").GetInt32());
        Assert.Equal([("dbo.Visible", 4)], References(outline));
        Assert.Equal("dbo.Known", outline.GetProperty("calledProcedures")[0].GetProperty("name").GetString());
        Assert.DoesNotContain("Hidden", outline.GetRawText());
    }

    [Theory]
    [InlineData("SELECT FROM dbo.Hidden;")]
    [InlineData("SELECT N'Hidden")]
    public void ParseFailureReportsLocationAndKeepsCommentNavigation(string invalid)
    {
        var outline = Outline("CREATE PROC dbo.Sample AS\n-- Step 1\n" + invalid);

        Assert.Equal("parse_failed", outline.GetProperty("analysisStatus").GetString());
        Assert.Equal(3, outline.GetProperty("parseErrorLine").GetInt32());
        Assert.Equal(2, outline.GetProperty("sectionComments")[0].GetProperty("line").GetInt32());
        Assert.DoesNotContain("Hidden", outline.GetRawText());
    }

    [Fact]
    public void QuotedSqlStaysPrivateEvenWhenALaterTokenIsInvalid()
    {
        const string sql = "CREATE PROC dbo.Sample AS\nSELECT N'\n-- Step 1 Hidden\nEXEC(@sql)';";
        var outline = Outline(sql);
        Assert.Equal("static_only", outline.GetProperty("analysisStatus").GetString());
        Assert.Empty(References(outline));
        Assert.DoesNotContain("Hidden", outline.GetRawText());
        Assert.DoesNotContain("Hidden", Outline(sql + "\nSELECT 'unfinished").GetRawText());
    }

    [Fact]
    public void OnlyDistinctOverflowFlagsTruncationAndLaterDynamicSqlIsStillReported()
    {
        var sql = "CREATE PROC dbo.Sample AS\n" + string.Concat(Enumerable.Range(1, 60)
            .Select(i => $"SELECT * FROM dbo.T{i};\n")) + "SELECT * FROM dbo.T1;\n";
        Assert.Empty(Outline(sql).GetProperty("truncatedSections").EnumerateArray());

        var outline = Outline(sql + "SELECT * FROM dbo.T61;\nEXEC(@sql);");
        var references = References(outline);
        Assert.Equal(60, references.Length);
        Assert.Equal(("dbo.T60", 61), references[^1]);
        Assert.Equal("staticObjectReferences", Assert.Single(outline.GetProperty("truncatedSections")
            .EnumerateArray()).GetString());
        Assert.Equal(64, outline.GetProperty("firstDynamicSqlLine").GetInt32());
    }

    [Fact]
    public void ReferenceLimitFollowsSourceOrderAcrossCtesAndReportsOtherClippedSections()
    {
        var ctes = Enumerable.Range(1, 61).Select(i => $"c{i} AS (SELECT * FROM dbo.T{i})");
        var outline = Outline("CREATE PROC dbo.Sample AS\nWITH " + string.Join(",\n", ctes)
            + "\nSELECT * FROM dbo.LastSource;");

        var references = References(outline);
        Assert.Equal(60, references.Length);
        Assert.Equal(("dbo.T60", 61), references[^1]);
        Assert.Equal(["ctes", "staticObjectReferences"],
            outline.GetProperty("truncatedSections").Deserialize<string[]>()!);
    }
}
