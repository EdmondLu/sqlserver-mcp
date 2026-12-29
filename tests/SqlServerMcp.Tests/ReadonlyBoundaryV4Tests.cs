using System.Text.Json;
using ModelContextProtocol.Protocol;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class ReadonlyBoundaryV4Tests
{
    private static ReadonlySqlGuard Guard(bool crossDatabase = false, bool linked = true)
    {
        var config = new V4Config
        {
            ConfigVersion = 1,
            Profiles = new()
            {
                ["home"] = new()
                {
                    Permissions = ["SELECT", "SHOWPLAN"],
                    AllowDmvQueries = true, AllowCrossDatabase = crossDatabase,
                    LinkedReadServers = linked ? ["SampleLink"] : []
                },
                ["read"] = new() { Permissions = ["SELECT"] }
            },
            Connections = new()
            {
                ["lab"] = new()
                {
                    Server = "lab.invalid", CredentialId = "sample",
                    Databases = new()
                    {
                        ["HomeDb"] = new() { Profile = "home" },
                        ["ReadDb"] = new() { Profile = "read" },
                        ["PlanDb"] = new(),
                        ["ClosedDb"] = new() { Profile = "metadata-only" }
                    }
                }
            }
        };
        var catalog = ConfigCompiler.Compile(config, "test.json");
        return new ReadonlySqlGuard(catalog.Targets.Single(t => t.Database == "HomeDb"));
    }

    private static void Rejected(Action validate) =>
        Assert.Equal(ErrorCodes.SqlGuardRejected, Assert.Throws<SqlMcpException>(validate).ErrorCode);

    [Theory]
    [InlineData("SELECT * FROM CHANGETABLE(CHANGES ClosedDb.dbo.Items, 0) AS c")]
    [InlineData("SELECT * FROM CONTAINSTABLE(ClosedDb.dbo.Items, label, 'sample') AS f")]
    [InlineData("SELECT * FROM SEMANTICKEYPHRASETABLE(ClosedDb.dbo.Items, *) AS s")]
    [InlineData("SELECT * FROM CHANGETABLE(VERSION ClosedDb.dbo.Items, (id), (1)) AS c")]
    [InlineData("SELECT * FROM OPENXML(@n, '/x') WITH ClosedDb.dbo.Items")]
    [InlineData("SELECT * FROM FREETEXTTABLE(Link.ReadDb.dbo.Items, label, 'sample') AS f")]
    [InlineData("SELECT * FROM dbo.Items PIVOT (ClosedDb.dbo.f(id) FOR label IN ([z])) AS p")]
    [InlineData("SELECT ClosedDb.$PARTITION.p(1)")]
    [InlineData("SELECT * FROM OPENROWSET(PROVIDER='CosmosDB', CONNECTION='sample', OBJECT='items') AS r")]
    [InlineData("SELECT * FROM ::fn_sample(1)")]
    [InlineData("SELECT * FROM OPENJSON(N'[]') WITH (x dbo.Kind)")]
    [InlineData("SELECT dbo.Kind::Label")]
    [InlineData("SELECT @item.Label")]
    [InlineData("SELECT * FROM PREDICT(MODEL = @m, DATA = dbo.Items AS i) WITH (score float) AS p")]
    [InlineData("SELECT dbo.Kind::Parse('x')")]
    [InlineData("SELECT CAST(1 AS dbo.Kind)")]
    [InlineData("SELECT CAST('x' AS dbo.SYSNAME)")]
    [InlineData("SELECT CAST('x' AS sys.Kind)")]
    [InlineData("SELECT CAST('x' AS [sys.sysname])")]
    [InlineData("SELECT * FROM dbo.Items i CROSS APPLY ClosedDb.doc.nodes('/x') AS n(item)")]
    [InlineData("SELECT ClosedDb.dbo.value('(/x)[1]', 'int') FROM dbo.Items AS ClosedDb")]
    [InlineData("SELECT ClosedDb.dbo.query('/x') WHERE EXISTS (SELECT 1 FROM dbo.Items AS ClosedDb)")]
    [InlineData("SELECT Link.ClosedDb.dbo.exist('/x') FROM Link.ClosedDb")]
    [InlineData("SELECT * FROM OPENROWSET(SAMPLE, 1) AS r")]
    [InlineData("SELECT * FROM SYS.DM_EXEC_REQUESTS")]
    [InlineData("SELECT 1 WHERE EXISTS (SELECT 1 FROM readdb.dbo.Items)")]
    [InlineData("SELECT 1 WHERE EXISTS (SELECT 1 FROM ClosedDb.dbo.Items)")]
    [InlineData("SELECT (SELECT ClosedDb.dbo.Items.id) FROM dbo.Items")]
    [InlineData("SELECT ClosedDb.dbo.Items.* FROM dbo.Items")]
    [InlineData("SELECT Link.ReadDb.dbo.Items.id FROM dbo.Items")]
    [InlineData("SELECT @doc.modify('/x')")]
    [InlineData("SELECT (i.doc).custom() FROM dbo.Items i")]
    [InlineData("SELECT 1 WHERE EXISTS (SELECT ClosedDb.dbo.f(1))")]
    [InlineData("SELECT 1 WHERE EXISTS (SELECT 1 FROM ClosedDb.dbo.f(1))")]
    public void RejectsUncheckedSources(string sql)
    {
        var guard = Guard(true);
        Rejected(() => guard.ValidateReadonlyQuery(sql));
        Rejected(() => guard.ValidateShowplanQuery(sql));
        Rejected(() => guard.ValidateReadonlyBatch(sql));
    }

    [Theory]
    [InlineData("INSERT #t SELECT id FROM (MERGE dbo.Items AS t USING #t AS s ON t.id = s.id WHEN MATCHED THEN DELETE OUTPUT deleted.id) AS changes(id); SELECT 1;")]
    [InlineData("INSERT #t SELECT id FROM (DELETE FROM #u OUTPUT deleted.id) AS changes(id); SELECT 1;")]
    [InlineData("UPDATE Target SET id = 1 FROM #t AS target; SELECT 1;")]
    [InlineData("WITH target AS (SELECT id FROM #t) DELETE FROM Target; SELECT 1;")]
    [InlineData("WITH target AS (SELECT id FROM #t) DELETE target FROM dbo.Items AS Target; SELECT 1;")]
    [InlineData("WITH target AS (SELECT id FROM #t) DELETE target FROM dbo.target; SELECT 1;")]
    [InlineData("UPDATE #t SET id = 1 FROM dbo.Items AS [#t]; SELECT 1;")]
    [InlineData("WITH [#t] AS (SELECT id FROM dbo.Items) DELETE FROM #t; SELECT 1;")]
    [InlineData("DECLARE @t dbo.SampleType; SELECT 1;")]
    [InlineData("CREATE TABLE #t (id dbo.Kind); SELECT id FROM #t;")]
    [InlineData("WITH t AS (SELECT id FROM #t) UPDATE t SET id = 2 FROM (SELECT id FROM dbo.Items) AS t; SELECT 1;")]
    [InlineData("SELECT id FROM dbo.Items AS ClosedDb; SELECT ClosedDb.dbo.exist('/x');")]
    public void RejectsUnsafeBatchConstructs(string sql) => Rejected(() => Guard().ValidateReadonlyBatch(sql));

    [Fact]
    public void AllowsSysnameInDiagnosticBatch() =>
        Guard().ValidateReadonlyBatch("DECLARE @name SYSNAME; CREATE TABLE #t (label Sys.SysName); SELECT @name FROM #t;");

    [Fact]
    public void AllowsUnambiguousLocalWrites()
    {
        Guard().ValidateReadonlyBatch("""
            CREATE TABLE #items (id int);
            INSERT #items SELECT id FROM dbo.Items;
            WITH pending AS (SELECT id FROM #items)
            UPDATE t SET id = 2 FROM pending AS t WHERE t.id = 1;
            WITH changed AS (SELECT id FROM #items)
            DELETE changed FROM changed WHERE id = 2;
            SELECT id FROM #items;
            """);
    }

    [Theory]
    [InlineData("SELECT CAST('x' AS sysname), CAST(1 AS int), CONVERT(nvarchar(12), 2)")]
    [InlineData("SELECT CAST('x' AS SYSNAME), CONVERT(SysName, 'y')")]
    [InlineData("SELECT CAST('x' AS sys.sysname), CONVERT([SyS].[SySnAmE], 'y')")]
    [InlineData("SELECT doc.query('/x'), (i.doc).value('(/x)[1]', 'int'), CAST(i.doc AS xml).exist('/x') FROM dbo.Items i")]
    [InlineData("SELECT (i.doc).query('/x'), (i.doc).exist('/x') FROM dbo.Items i")]
    [InlineData("SELECT @doc.exist('/x'), (n.item).value('.', 'int') FROM @doc.nodes('/x') n(item)")]
    [InlineData("SELECT * FROM OPENJSON(N'[1]') j CROSS APPLY STRING_SPLIT('a,b', ',') s CROSS JOIN GENERATE_SERIES(1,2) g")]
    [InlineData("SELECT * FROM dbo.Items PIVOT (SUM(id) FOR label IN ([z])) AS p")]
    [InlineData("SELECT * FROM CHANGETABLE(CHANGES dbo.Items, 0) AS c")]
    [InlineData("SELECT * FROM SYS.DM_EXEC_DESCRIBE_FIRST_RESULT_SET(N'SELECT 1 AS id', NULL, 0)")]
    [InlineData("SELECT * FROM FREETEXTTABLE(dbo.Items, label, 'sample') AS f")]
    [InlineData("SELECT * FROM OPENXML(@n, '/x') WITH (id int)")]
    [InlineData("WITH c AS (SELECT * FROM dbo.Items) SELECT * FROM c JOIN (VALUES (1)) v(id) ON c.id=v.id")]
    public void AllowsLocalDiagnostics(string sql)
    {
        var guard = Guard();
        guard.ValidateReadonlyQuery(sql);
        guard.ValidateShowplanQuery(sql);
        guard.ValidateReadonlyBatch(sql);
    }

    [Theory]
    [InlineData("Test", "SELECT i.doc.value('(/x)[1]', 'int') FROM dbo.Items i", "(i.doc).value(")]
    [InlineData("Main", "SELECT n.item.value('.', 'int') FROM @doc.nodes('/x') n(item)", "(n.item).value(")]
    [InlineData("Test", "SELECT i.doc.query('/x') FROM dbo.Items i", "(i.doc).query(")]
    [InlineData("Main", "SELECT i.doc.exist('/x') FROM dbo.Items i", "(i.doc).exist(")]
    public async Task AmbiguousXmlCallsReturnParenthesesHint(string database, string sql, string example)
    {
        var credentials = new SqlServerRouterTests.Credentials();
        var target = SqlServerRouterTests.Router(credentials).Lookup("dev", database);
        using var logger = new LoggerConfiguration().CreateLogger();
        var service = new BoundTool(target, logger);
        foreach (var result in new[]
        {
            await service.InvokeAsync("run_readonly_query", ctx => QueryTools.RunReadonlyQuery(ctx, sql)),
            await service.InvokeAsync("run_readonly_batch", ctx => QueryTools.RunReadonlyBatch(ctx, sql)),
            await service.InvokeAsync("explain_query_plan", ctx => QueryTools.ExplainQueryPlan(ctx, sql))
        })
        {
            Assert.True(result.IsError);
            var content = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
            var error = JsonSerializer.Deserialize<JsonElement>(content.Text);
            Assert.Equal(ErrorCodes.SqlGuardRejected, error.GetProperty("errorCode").GetString());
            var hint = error.GetProperty("hint").GetString();
            Assert.Contains("XML", hint);
            Assert.Contains(example, hint);
            Assert.Contains("保留库名", hint);
            Assert.DoesNotContain("去掉库名前缀", hint);
            Assert.DoesNotContain("schema.object", hint);
        }
        Assert.Equal(0, credentials.Reads);
    }

    [Theory]
    [InlineData("SELECT OtherDb.dbo.value('(/x)[1]', 'int') FROM dbo.Items i")]
    [InlineData("SELECT ClosedDb.dbo.value('(/x)[1]', 'int') FROM dbo.Items AS ClosedDb")]
    [InlineData("SELECT OtherDb.dbo.query('/x') WHERE EXISTS (SELECT 1 FROM dbo.Items AS OtherDb)")]
    [InlineData("SELECT Link.ClosedDb.dbo.exist('/x') FROM Link.ClosedDb")]
    [InlineData("SELECT i.doc.value(1) FROM dbo.Items i")]
    public void QualifiedFunctionsRetainDatabaseHint(string sql)
    {
        var error = Assert.Throws<SqlMcpException>(() => Guard(true).ValidateReadonlyQuery(sql));
        Assert.Equal(ErrorCodes.SqlGuardRejected, error.ErrorCode);
        Assert.Contains("database", error.Hint);
        Assert.DoesNotContain("XML", error.Hint);
    }

    [Theory]
    [InlineData("SELECT 1 WHERE EXISTS (SELECT 1 FROM ReadDb.dbo.Items)")]
    [InlineData("SELECT ReadDb.dbo.Items.id, ReadDb.dbo.Items.* FROM ReadDb.dbo.Items")]
    [InlineData("SELECT * FROM CHANGETABLE(CHANGES ReadDb.dbo.Items, 0) AS c")]
    [InlineData("SELECT * FROM CONTAINSTABLE(ReadDb.dbo.Items, label, 'sample') AS f")]
    [InlineData("SELECT ReadDb.$PARTITION.p(1)")]
    [InlineData("SELECT ReadDb.dbo.value(1) FROM dbo.Items AS ReadDb")]
    [InlineData("SELECT ReadDb.dbo.value('(/x)[1]', 'int') FROM dbo.Items AS ReadDb")]
    public void LocalReferencesRequireTheExactPermission(string sql)
    {
        Rejected(() => Guard().ValidateReadonlyQuery(sql));
        var guard = Guard(true);
        guard.ValidateReadonlyQuery(sql);
        guard.ValidateReadonlyBatch(sql);
        Rejected(() => guard.ValidateShowplanQuery(sql));
        guard.ValidateShowplanQuery(sql.Replace("ReadDb", "PlanDb", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT * FROM RemoteDb.dbo.Items')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT 1 AS id') a CROSS JOIN OPENQUERY(SampleLink, 'SELECT 2 AS id') b")]
    [InlineData("SELECT * FROM OPENQUERY([SampleLink], 'SELECT 1 WHERE EXISTS (SELECT 1 FROM ClosedDb.dbo.Items)')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'WITH c AS (SELECT * FROM RemoteDb.dbo.Items) SELECT * FROM c') r JOIN dbo.Items i ON i.id=r.id")]
    public void RemoteCatalogIsNotALocalTarget(string sql)
    {
        var guard = Guard();
        guard.ValidateReadonlyQuery(sql);
        guard.ValidateShowplanQuery(sql);
        Rejected(() => guard.ValidateReadonlyBatch(sql));
        Rejected(() => Guard(linked: false).ValidateReadonlyQuery(sql));
    }

    [Theory]
    [InlineData("SELECT * FROM OPENQUERY(samplelink, 'SELECT 1')")]
    [InlineData("SELECT * FROM OPENQUERY(OtherLink, 'SELECT 1')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT 1 AS id') a CROSS JOIN OPENQUERY(OtherLink, 'SELECT 2 AS id') b")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT 1 AS id') a CROSS JOIN OPENQUERY(SampleLink, 'SELECT * FROM master.sys.tables') b")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT 1') a WHERE EXISTS (SELECT 1 FROM RemoteDb.dbo.Items)")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT * FROM OPENQUERY(SampleLink, ''SELECT 1'')')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT * FROM Link.RemoteDb.dbo.Items')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT Link.RemoteDb.dbo.Items.id FROM dbo.Items')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT master.dbo.value(1) FROM dbo.Items AS master')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT * FROM [MaStEr ].sys.tables')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT 1 WHERE EXISTS (SELECT 1 FROM tempdb..Items)')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT * FROM CHANGETABLE(CHANGES msdb.dbo.Items, 0) AS c')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT NEXT VALUE FOR dbo.Seq')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT * FROM OPENROWSET(SAMPLE, 1) AS r')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT 1; SELECT 2')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'SELECT 1 AS id INTO dbo.Items')")]
    [InlineData("SELECT * FROM OPENQUERY(SampleLink, 'DELETE FROM dbo.Items')")]
    public void RejectsUnsafeOrUnlistedRemoteQueries(string sql)
    {
        var guard = Guard(true);
        Rejected(() => guard.ValidateReadonlyQuery(sql));
        Rejected(() => guard.ValidateShowplanQuery(sql));
    }
}
