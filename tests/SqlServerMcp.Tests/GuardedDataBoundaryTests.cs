using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class GuardedDataBoundaryTests
{
    private static GuardedDataPlan Plan(string sql, bool requireWhere, params string[] permissions)
        => GuardedDataSql.Authorize(sql, new DatabasePolicy("sample", new PermissionProfile
        {
            Permissions = permissions.Length == 0 ? ["SELECT", "INSERT", "UPDATE", "DELETE"] : permissions,
            RequireWhere = requireWhere
        }, []));

    [Theory]
    [InlineData("INSERT dbo.Sample DEFAULT VALUES", SqlPermission.Insert)]
    [InlineData("INSERT dbo.Sample (Id, Label) VALUES (1, N'a; GO'), (2, N'--')", SqlPermission.Insert)]
    [InlineData("UPDATE dbo.Sample SET Qty = Qty + 1 WHERE Id = 1", SqlPermission.Update)]
    [InlineData("DELETE dbo.Sample WHERE Id IN (1,2)", SqlPermission.Delete)]
    [InlineData("UPDATE dbo.Sample SET Qty = (SELECT MAX(Qty) FROM dbo.Seed) WHERE Id = 1",
        SqlPermission.Update | SqlPermission.Select)]
    [InlineData("DELETE t FROM dbo.Sample AS t JOIN dbo.Seed AS s ON t.Id = s.Id WHERE s.Qty < 10",
        SqlPermission.Delete | SqlPermission.Select)]
    [InlineData("DELETE dbo.Sample WHERE EXISTS (SELECT 1 FROM dbo.Seed s WHERE s.Id = Sample.Id)",
        SqlPermission.Delete | SqlPermission.Select)]
    [InlineData("INSERT dbo.Sample VALUES ((SELECT COUNT(*) FROM dbo.Seed))",
        SqlPermission.Insert | SqlPermission.Select)]
    public void RequiredPermissionsFollowSyntax(string sql, SqlPermission expected)
    {
        var permissions = DatabasePolicy.Names.Where(p => expected.HasFlag(p.Value)).Select(p => p.Key).ToArray();
        var plan = Plan(sql, true, permissions);
        Assert.Equal(expected, plan.Required);
        Assert.Equal(expected & ~SqlPermission.Select, Assert.Single(plan.Statements).Operation);
        foreach (var missing in permissions)
        {
            string[] reduced = [.. permissions.Except([missing]), "SHOWPLAN"];
            var denied = Assert.Throws<SqlMcpException>(() => Plan(sql, true, reduced));
            Assert.Equal(ErrorCodes.SqlGuardRejected, denied.ErrorCode);
        }
    }

    [Theory]
    [InlineData("SELECT value FROM GENERATE_SERIES(1, 10)")]
    [InlineData("SELECT CAST(value AS int) FROM STRING_SPLIT(N'1,2,3', ',')")]
    [InlineData("SELECT CAST(value AS int) FROM OPENJSON(N'[1,2,3]')")]
    [InlineData("SELECT ROW_NUMBER() OVER(ORDER BY v.n) FROM (VALUES(4),(3)) AS v(n)")]
    public void InsertSelectSupportsBoundedRowGenerators(string source)
    {
        var plan = Plan($"INSERT dbo.Sample(Id) {source};", requireWhere: true);
        Assert.Equal(SqlPermission.Insert | SqlPermission.Select, plan.Required);
    }

    [Theory]
    [InlineData("INSERT dbo.Sample SELECT TOP (10) object_id FROM sys.all_objects")]
    [InlineData("UPDATE dbo.Sample SET Qty = (SELECT COUNT(*) FROM [sys].[objects]) WHERE Id = 1")]
    [InlineData("WITH src AS (SELECT id FROM sysobjects) INSERT dbo.Sample SELECT id FROM src")]
    [InlineData("DELETE dbo.Sample WHERE Id IN (SELECT id FROM dbo.[SysComments])")]
    public void CatalogReadsRequireViewDefinitionBeforeOpeningADataConnection(string sql)
    {
        var error = Assert.Throws<SqlMcpException>(() => Plan(sql, true));
        Assert.Equal(ErrorCodes.SqlGuardRejected, error.ErrorCode);
        Assert.Contains("VIEW DEFINITION", error.Message);

        var plan = Plan(sql, true, "SELECT", "VIEW DEFINITION", "INSERT", "UPDATE", "DELETE");
        Assert.Equal(SqlPermission.Select | Assert.Single(plan.Statements).Operation, plan.Required);
        Assert.Throws<SqlMcpException>(() => Plan(sql, true, "VIEW DEFINITION", "INSERT", "UPDATE", "DELETE"));
    }

    [Theory]
    [InlineData("sys.dm_exec_sessions")]
    [InlineData("sys.sql_modules")]
    [InlineData("INFORMATION_SCHEMA.TABLES")]
    [InlineData("sysprocesses")]
    [InlineData("dbo.syscacheobjects")]
    public void CatalogGrantDoesNotEnableDiagnosticOrOtherSystemSources(string source)
    {
        var error = Assert.Throws<SqlMcpException>(() =>
            Plan($"INSERT dbo.Sample SELECT COUNT(*) FROM {source}", true, "SELECT", "VIEW DEFINITION", "INSERT"));
        Assert.Equal(ErrorCodes.SqlGuardRejected, error.ErrorCode);
    }

    [Theory]
    [InlineData("dbo.objects")]
    [InlineData("dbo.all_objects")]
    [InlineData("demo.syscomments")]
    [InlineData("demo.sysprocesses")]
    [InlineData("dbo.SystemEvents")]
    public void OrdinaryTablesKeepNormalReadPermissions(string source)
    {
        var plan = Plan($"INSERT dbo.Sample SELECT COUNT(*) FROM {source}", true, "SELECT", "INSERT");
        Assert.Equal(SqlPermission.Select | SqlPermission.Insert, plan.Required);
    }

    [Fact]
    public void BatchPreservesLiteralsAndCountsEachOperationOnce()
    {
        const string sql = """
            -- INSERT is followed by a line comment
            INSERT dbo.Sample(Label) VALUES (N'quoted ''; DELETE dbo.Sample; --'); -- terminator
            WITH src AS (SELECT 1 AS Id UNION ALL SELECT 2)
            UPDATE t SET Qty = 1 FROM dbo.Sample t JOIN src s ON t.Id = s.Id WHERE t.Qty IS NULL;
            DELETE dbo.Sample WHERE Id = 2;
            """;
        var plan = Plan(sql, requireWhere: true);
        Assert.Equal(SqlPermission.Insert | SqlPermission.Select | SqlPermission.Update | SqlPermission.Delete, plan.Required);
        Assert.Equal([2, 3, 5], plan.Statements.Select(s => s.Line));
        Assert.Contains("N'quoted ''; DELETE dbo.Sample; --'", plan.Statements[0].Sql);
        foreach (var statement in plan.Statements)
        {
            var reparsed = Plan(statement.Sql, requireWhere: true);
            Assert.Equal(statement.Operation, Assert.Single(reparsed.Statements).Operation);
        }
    }

    [Fact]
    public void ResolvesOuterAliasesAndChecksAllDistinctTargetsAsValues()
    {
        var plan = Plan("""
            INSERT dbo.[Sample]]Rows] (Id) VALUES (1);
            UPDATE target SET Qty = (SELECT MAX(target.Qty) FROM dbo.Seed AS target)
                FROM dbo.[Sample]]Rows] AS target WHERE target.Id = 1;
            DELETE t FROM (dbo.[ToClean] AS t JOIN dbo.Seed AS s ON s.Id = t.Id) WHERE s.Id = 1;
            """, requireWhere: true);
        Assert.Equal(["[dbo].[Sample]]Rows]", "[dbo].[Sample]]Rows]", "[dbo].[ToClean]"],
            plan.Statements.Select(s => s.Target));
        using var command = new SqlCommand();
        WriteCommands.ConfigureTargetCheck(command, plan.Statements.Select(s => s.Target));
        Assert.Equal(2, command.Parameters.Count);
        Assert.Equal("[dbo].[Sample]]Rows]", command.Parameters[0].Value);
        Assert.Equal("[dbo].[ToClean]", command.Parameters[1].Value);
        Assert.Equal(SqlDbType.NVarChar, command.Parameters[0].SqlDbType);
        Assert.DoesNotContain("Sample", command.CommandText);
        Assert.Contains("sys.tables", command.CommandText);
        Assert.Contains("is_external = 0", command.CommandText);
    }

    [Theory]
    [InlineData("UPDATE T SET Qty = 1 FROM dbo.Sample AS t WHERE t.Id = 1")]
    [InlineData("DELETE T FROM dbo.Sample AS t WHERE t.Id = 1")]
    public void CaseOnlyAliasMatchChecksCatalogCollationBeforeWriting(string sql)
    {
        var statement = Assert.Single(Plan(sql, true).Statements);
        Assert.Equal("[dbo].[Sample]", statement.Target);
        Assert.StartsWith("IF N'T' COLLATE CATALOG_DEFAULT <> N't' THROW ", statement.Sql);
        Assert.EndsWith(sql, statement.Sql);
    }

    [Fact]
    public void QuotedAliasCheckKeepsExactlyOneWriteBeforeTheRowCount()
    {
        const string sql = "DELETE [T's] FROM dbo.Sample AS [t's] WHERE [t's].Id = 1";
        var statement = Assert.Single(Plan(sql, true).Statements);
        using var command = new SqlCommand();
        WriteCommands.ConfigureCountedDml(command, statement.Sql);

        var parser = new TSql180Parser(initialQuotedIdentifiers: true);
        var script = Assert.IsType<TSqlScript>(parser.Parse(new StringReader(command.CommandText), out var errors));
        Assert.Empty(errors);
        Assert.Collection(Assert.Single(script.Batches).Statements,
            check => Assert.IsType<ThrowStatement>(Assert.IsType<IfStatement>(check).ThenStatement),
            write => Assert.IsType<DeleteStatement>(write),
            count => Assert.IsType<SetVariableStatement>(count));
    }

    [Fact]
    public void CaseDistinctAliasesPreferTheExactOuterTarget()
    {
        const string sql = "DELETE T FROM dbo.Seed t JOIN dbo.Sample T ON t.Id = T.Id WHERE t.Id = 1";
        var statement = Assert.Single(Plan(sql, true).Statements);
        Assert.Equal("[dbo].[Sample]", statement.Target);
        Assert.Equal(sql, statement.Sql);
    }

    [Theory]
    [InlineData("UPDATE t SET Qty = 1 FROM dbo.Sample a WHERE a.Id = 2")]
    [InlineData("DELETE Ab FROM dbo.Sample aB JOIN dbo.Seed AB ON aB.Id = AB.Id WHERE AB.Id = 1")]
    [InlineData("UPDATE t SET Qty = 1 FROM dbo.Sample t JOIN dbo.Other t ON 1=1 WHERE t.Id = 1")]
    [InlineData("DELETE t FROM (SELECT Id FROM dbo.Sample) t WHERE t.Id = 1")]
    [InlineData("WITH sample AS (SELECT * FROM dbo.Sample) DELETE sample WHERE Id = 2")]
    [InlineData("DELETE t FROM sys.objects t WHERE t.object_id = 1")]
    public void RejectsWritesWithoutAnUnambiguousLocalTable(string sql)
    {
        var error = Assert.Throws<SqlMcpException>(() => Plan(sql, requireWhere: true));
        Assert.Equal(ErrorCodes.SqlGuardRejected, error.ErrorCode);
    }

    [Theory]
    [InlineData("UPDATE dbo.Sample SET Qty = 0 /* WHERE Id = 1 */")]
    [InlineData("DELETE dbo.Sample WHERE 1 = 1")]
    [InlineData("UPDATE dbo.Sample SET Qty = 0 WHERE Id = 2 OR (2 > 1)")]
    [InlineData("DELETE dbo.Sample WHERE NOT (1 = 0 AND Id = 42)")]
    [InlineData("UPDATE dbo.Sample SET Qty = (SELECT MAX(Qty) FROM dbo.Seed WHERE Id = 1)")]
    public void WherePolicyChecksTheModificationAndRejectsUnfilteredBranches(string sql)
    {
        var error = Assert.Throws<SqlMcpException>(() => Plan(sql, requireWhere: true));
        Assert.Equal(ErrorCodes.SqlGuardRejected, error.ErrorCode);
        Assert.Single(Plan(sql, requireWhere: false).Statements);
    }

    [Theory]
    [InlineData("INSERT dbo.Sample SELECT Id FROM (DELETE dbo.Seed OUTPUT deleted.Id) d")]
    [InlineData("INSERT dbo.Sample EXEC dbo.Seed")]
    [InlineData("UPDATE dbo.Sample SET Qty = 1 OUTPUT inserted.Id INTO dbo.LogRows WHERE Id = 1")]
    [InlineData("DELETE dbo.Sample OUTPUT deleted.Id WHERE Id = 1")]
    [InlineData("DELETE dbo.Sample WHERE Id IN (SELECT Id FROM OtherDb.dbo.Seed)")]
    [InlineData("INSERT dbo.Sample SELECT * FROM OPENQUERY(RemoteNode, 'SELECT 1')")]
    [InlineData("UPDATE t SET Qty = 1 FROM OtherDb.dbo.Sample t WHERE t.Id = 2")]
    [InlineData("WITH src AS (SELECT * FROM OtherDb.dbo.Seed) INSERT dbo.Sample SELECT * FROM src")]
    [InlineData("INSERT dbo.Sample SELECT * FROM dbo.ReadSeed()")]
    [InlineData("INSERT dbo.Sample VALUES (OtherDb.dbo.NextId())")]
    [InlineData("INSERT dbo.Sample VALUES (NEXT VALUE FOR dbo.S)")]
    [InlineData("INSERT dbo.Sample VALUES (1);\nGO")]
    [InlineData("INSERT dbo.Sample VALUES (1); COMMIT TRANSACTION;")]
    [InlineData("UPDATE dbo.Sample SET Qty = 1 WHERE CURRENT OF sample_cursor")]
    public void UnsafeConstructsAreRejectedEvenWithOptionalWhere(string sql)
    {
        var error = Assert.Throws<SqlMcpException>(() => Plan(sql, requireWhere: false));
        Assert.Equal(ErrorCodes.SqlGuardRejected, error.ErrorCode);
    }

    [Fact]
    public void OversizedBatchesAreRejectedBeforeExecution()
    {
        const string insert = "INSERT dbo.Sample VALUES (1);";
        Assert.Equal(150, Plan(string.Concat(Enumerable.Repeat(insert, 150)), true).Statements.Length);
        Assert.Throws<SqlMcpException>(() => Plan(string.Concat(Enumerable.Repeat(insert, 151)), true));
        Assert.Throws<SqlMcpException>(() => Plan(insert + new string(' ', 1_048_576), true));
    }
}
