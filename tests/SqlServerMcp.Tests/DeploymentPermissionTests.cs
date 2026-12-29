using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Features.Writes;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Runtime;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class DeploymentPermissionTests
{
    [Fact]
    public void DeploymentRequiresTheExactAuthorizedDatabaseAndWritableState()
    {
        DeploymentService.VerifyDeploymentTarget("Sample", "Sample", "READ_WRITE");
        foreach (var (database, state) in new[] { ("sample", "READ_WRITE"), ("Sample", "READ_ONLY"), ("Sample", "") })
        {
            var error = Assert.Throws<SqlMcpException>(() =>
                DeploymentService.VerifyDeploymentTarget("Sample", database, state));
            Assert.Equal(ErrorCodes.DeploymentNotAllowed, error.ErrorCode);
        }
    }

    private static readonly string[] DeploymentPermissions =
    [
        "PROCEDURE", "FUNCTION", "VIEW", "TRIGGER", "TYPE",
        "CREATE TABLE", "ALTER TABLE", "MANAGE INDEX", "DROP INDEX"
    ];

    private const string CreateProcedure = "CREATE OR ALTER PROCEDURE dbo.SampleProc AS SELECT 1;";
    private const string CreateIndex = "CREATE INDEX IX_Sample ON dbo.Sample(Id)";
    private const string AddTableProperty = """
        EXEC sys.sp_addextendedproperty @name = N'Note', @value = N'Sample',
            @level0type = N'SCHEMA', @level0name = N'dbo',
            @level1type = N'TABLE', @level1name = N'Sample',
            @level2type = N'INDEX', @level2name = N'IX_Sample';
        """;
    private const string MixedScript = """
        CREATE TABLE dbo.Sample (Id int);
        GO
        IF OBJECT_ID(N'dbo.Sample', N'U') IS NOT NULL
        BEGIN
            ALTER TABLE dbo.Sample ADD Label int NULL;
            CREATE INDEX IX_Label ON dbo.Sample(Label);
        END;
        """;

    [Theory]
    [InlineData("PROCEDURE", SqlPermission.Procedure, CreateProcedure)]
    [InlineData("PROCEDURE", SqlPermission.Procedure, "ALTER PROCEDURE dbo.SampleProc AS SELECT 1;")]
    [InlineData("FUNCTION", SqlPermission.Function, "CREATE OR ALTER FUNCTION dbo.F() RETURNS int AS BEGIN RETURN 1; END;")]
    [InlineData("FUNCTION", SqlPermission.Function, "ALTER FUNCTION dbo.F() RETURNS int AS BEGIN RETURN 1; END;")]
    [InlineData("VIEW", SqlPermission.View, "CREATE OR ALTER VIEW dbo.V AS SELECT 1 AS Id;")]
    [InlineData("VIEW", SqlPermission.View, "ALTER VIEW dbo.V AS SELECT 1 AS Id;")]
    [InlineData("VIEW", SqlPermission.View, "EXEC sys.sp_refreshview N'dbo.V';")]
    [InlineData("TRIGGER", SqlPermission.Trigger, "CREATE OR ALTER TRIGGER dbo.Tr ON dbo.Sample AFTER INSERT AS BEGIN SET NOCOUNT ON; END;")]
    [InlineData("TRIGGER", SqlPermission.Trigger, "ALTER TRIGGER dbo.Tr ON dbo.Sample AFTER INSERT AS BEGIN SET NOCOUNT ON; END;")]
    [InlineData("TYPE", SqlPermission.TableType, "CREATE TYPE dbo.IdList AS TABLE (Id int);")]
    [InlineData("CREATE TABLE", SqlPermission.CreateTable, "CREATE TABLE dbo.Sample (Id int);")]
    [InlineData("ALTER TABLE", SqlPermission.AlterTable, "ALTER TABLE dbo.Sample ADD Label int NULL;")]
    [InlineData("MANAGE INDEX", SqlPermission.ManageIndex, CreateIndex)]
    [InlineData("MANAGE INDEX", SqlPermission.ManageIndex, CreateIndex + " WITH (DROP_EXISTING = OFF);")]
    [InlineData("MANAGE INDEX", SqlPermission.ManageIndex, "ALTER INDEX IX_Sample ON dbo.Sample REBUILD;")]
    [InlineData("DROP INDEX", SqlPermission.DropIndex, "DROP INDEX IX_Sample ON dbo.Sample;")]
    public void EachOperationNeedsOnlyItsOwnGrant(string grant, SqlPermission permission, string sql)
    {
        var options = Target(grant);
        Assert.Equal(permission, options.Policy.Permissions);
        Assert.True(options.Policy.HasAnyDeployment);
        Assert.Equal(options.Database, options.RequireDeployment(options.Database));
        var batch = Assert.Single(new DdlDeploymentSqlGuard(options).ValidateAndBuildPlan(sql).Batches);
        Assert.Single(batch.TouchedTargets);

        // Other deployment and table grants never imply the required operation.
        var others = Target(DeploymentPermissions.Where(name => name != grant).ToArray());
        Assert.True(others.Policy.HasAnyDeployment);
        Assert.True(others.Policy.HasTableDeployment);
        AssertMissing(others, sql, grant);
    }

    [Theory]
    [InlineData("PROCEDURE", "AS SELECT 1;")]
    [InlineData("FUNCTION", "() RETURNS int AS BEGIN RETURN 1; END;")]
    [InlineData("VIEW", "AS SELECT 1 AS Id;")]
    [InlineData("TRIGGER", "ON dbo.Sample AFTER INSERT AS BEGIN SET NOCOUNT ON; END;")]
    [InlineData("TYPE", "AS TABLE (Id int);")]
    public void DropRequiresAnAuthorizedRecreationOfTheSameObject(string kind, string definition)
    {
        var drop = $"DROP {kind} IF EXISTS dbo.Subject;";
        var create = $"CREATE {kind} dbo.Subject {definition}";
        var script = $"{drop}\nGO\n{create}";
        var options = Target(kind);
        var plan = new DdlDeploymentSqlGuard(options).ValidateAndBuildPlan(script);

        Assert.Equal(2, plan.Batches.Length);
        var target = Assert.Single(plan.Batches[0].TouchedTargets);
        Assert.Equal(target, Assert.Single(plan.Batches[1].TouchedTargets));
        Assert.Equal(target, Assert.Single(plan.ModulesToSnapshot.Concat(plan.TableTypesToSnapshot)));

        var unrelated = Target("CREATE TABLE");
        AssertMissing(unrelated, create, kind);
        AssertMissing(unrelated, script, kind);
        AssertUnpaired(options, drop);
        AssertUnpaired(options, $"{drop}\nGO\nCREATE {kind} dbo.OtherSubject {definition}");
        AssertUnpaired(options, $"{create}\nGO\n{drop}");
    }

    [Fact]
    public void SameNameWithDifferentKindDoesNotPairWithDrop()
    {
        const string sql = """
            DROP PROCEDURE IF EXISTS dbo.Subject;
            GO
            CREATE VIEW dbo.Subject AS SELECT 1 AS Id;
            """;
        AssertUnpaired(Target("PROCEDURE", "VIEW"), sql);
    }

    [Theory]
    [InlineData("ALTER TABLE", "TRIGGER", "ALTER TABLE dbo.Sample ENABLE TRIGGER Tr;")]
    [InlineData("ALTER TABLE", "TRIGGER", "ALTER TABLE dbo.Sample DISABLE TRIGGER Tr;")]
    [InlineData("MANAGE INDEX", "DROP INDEX", CreateIndex + " WITH (DROP_EXISTING = ON);")]
    [InlineData("MANAGE INDEX", "DROP INDEX", CreateIndex + " WITH DROP_EXISTING;")]
    [InlineData("MANAGE INDEX", "DROP INDEX", "ALTER INDEX IX_Sample ON dbo.Sample DISABLE;")]
    [InlineData("MANAGE INDEX", "DROP INDEX", "ALTER INDEX ALL ON dbo.Sample DISABLE;")]
    [InlineData("ALTER TABLE", "MANAGE INDEX", AddTableProperty)]
    [InlineData("ALTER TABLE", "TRIGGER",
        "EXEC sys.sp_dropextendedproperty N'Note', N'SCHEMA', N'dbo', N'TABLE', N'Sample', N'TRIGGER', N'Tr';")]
    [InlineData("ALTER TABLE", "MANAGE INDEX",
        "EXEC sys.sp_updateextendedproperty N'Note', 1, N'SCHEMA', N'dbo', N'TABLE', N'Sample', N'index  ', N'IX';")]
    [InlineData("VIEW", "TRIGGER",
        "EXEC sys.sp_dropextendedproperty N'Note', N'SCHEMA', N'dbo', @level2name=N'Tr', @level1name=N'V', @level2type=N'TRIGGER ', @level1type=N'VIEW';")]
    public void CompoundOperationsRequireBothGrants(string first, string second, string sql)
    {
        var guard = new DdlDeploymentSqlGuard(Target(first, second));
        Assert.Single(guard.ValidateAndBuildPlan(sql).Batches);
        AssertMissing(Target(first), sql, second);
        AssertMissing(Target(second), sql, first);
    }

    [Theory]
    [InlineData("ALTER TABLE", "N'TABLE', N'Sample', N'COLUMN', N'Id'")]
    [InlineData("ALTER TABLE", "N'TABLE', N'Sample', N'CONSTRAINT', N'CK_Sample'")]
    [InlineData("VIEW", "N'VIEW', N'V', @level2type=NULL, @level2name=DEFAULT")]
    [InlineData("PROCEDURE", "N'PROCEDURE', N'P', @level2name=N'@id', @level2type=N'PARAMETER'")]
    [InlineData("FUNCTION", "N'FUNCTION', N'F'")]
    [InlineData("ALTER TABLE", "N'TABLE ', N'Sample', N'COLUMN ', N'Id'")]
    public void ExtendedPropertyChildrenCanInheritTheirParentGrant(string grant, string target)
    {
        var guard = new DdlDeploymentSqlGuard(Target(grant));
        Assert.Single(guard.ValidateAndBuildPlan(
            $"EXEC sys.sp_addextendedproperty N'Note', NULL, N'SCHEMA', N'dbo', {target};").Batches);
    }

    [Theory]
    [InlineData("N'UNKNOWN', N'Child'")]
    [InlineData("N'PARAMETER', N'@p'")]
    [InlineData("N'INDEX', NULL")]
    [InlineData("N'COLUMN'")]
    [InlineData("1, N'Child'")]
    [InlineData("@level2name=N'Child'")]
    [InlineData("@level2type=N'COLUMN', @level2name=N'Id', @LEVEL2TYPE=N'INDEX'")]
    [InlineData("@level1type=N'VIEW'")]
    [InlineData("@value=N'invalid'")]
    public void ExtendedPropertyRejectsUnknownLevelsAndInvalidBindingsEvenWithAllGrants(string tail)
    {
        AssertRejected(Target(DeploymentPermissions),
            $"EXEC sys.sp_dropextendedproperty N'Note', N'SCHEMA', N'dbo', N'TABLE', N'Sample', {tail};");
    }

    [Theory]
    [InlineData("N'SCHEMA', N'other', N'TABLE', N'Sample'")]
    [InlineData("N'UNKNOWN', N'dbo', N'TABLE', N'Sample'")]
    [InlineData("N'SCHEMA', N'dbo', N'UNKNOWN', N'Sample', N'INDEX', N'IX'")]
    public void ExtendedPropertyRequiresAKnownParentInAnAllowedSchema(string target)
    {
        AssertRejected(Target(DeploymentPermissions), $"EXEC sys.sp_addextendedproperty N'Note', 1, {target};");
    }

    [Fact]
    public void ConditionalStatementsInLaterBatchesAreCheckedIndividually()
    {
        var guard = new DdlDeploymentSqlGuard(Target("CREATE TABLE", "ALTER TABLE", "MANAGE INDEX"));
        var plan = guard.ValidateAndBuildPlan(MixedScript);
        Assert.Equal(2, plan.Batches.Length);
        Assert.Equal(2, plan.Batches[1].StatementKinds.Length);

        AssertMissing(Target("CREATE TABLE", "MANAGE INDEX"), MixedScript, "ALTER TABLE", line: 5);
        AssertMissing(Target("CREATE TABLE", "ALTER TABLE"), MixedScript, "MANAGE INDEX", line: 6);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingGrantInLastStatementRejectsEntireScriptBeforeCredentials(bool dryRun)
    {
        var options = Target("CREATE TABLE", "ALTER TABLE");
        var reader = new RejectingReader();
        var service = new TargetRuntime(options, reader, ToolResponse.GetSuccessPayloadLengthBytes).Services;

        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            service.Deployment.DeployTsqlScriptAsync(options.Database, null, MixedScript, dryRun, default));

        Assert.Equal(0, reader.Attempts);
        Assert.Equal(ErrorCodes.DeploymentGuardRejected, error.ErrorCode);
        Assert.Contains("MANAGE INDEX", error.Detail);
        Assert.Equal(6, error.LineNumber);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DataPermissionsDoNotEnableDeploymentOrPreview(bool dryRun)
    {
        var options = Target("INSERT", "UPDATE", "DELETE", "EXECUTE");
        Assert.True(options.Policy.AllowsProcedure("dbo", "SampleProc"));
        Assert.False(options.Policy.HasAnyDeployment);
        Assert.False(options.Policy.HasTableDeployment);
        Assert.Equal(ErrorCodes.DeploymentNotAllowed,
            Assert.Throws<SqlMcpException>(() => options.RequireDeployment(options.Database)).ErrorCode);
        AssertMissing(options, CreateProcedure, "PROCEDURE");

        var reader = new RejectingReader();
        var service = new TargetRuntime(options, reader, ToolResponse.GetSuccessPayloadLengthBytes).Services;
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            service.Deployment.DeployTsqlScriptAsync(options.Database, null, CreateProcedure, dryRun, default));

        Assert.Equal(0, reader.Attempts);
        Assert.Equal(ErrorCodes.DeploymentNotAllowed, error.ErrorCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CatalogSeedBatchChecksDefinitionGrantBeforeConnectionLookup(bool dryRun)
    {
        const string sql = "INSERT dbo.Sample VALUES (1); INSERT dbo.Sample SELECT TOP (1) object_id FROM sys.objects;";
        var reader = new RejectingReader();
        var limited = new TargetRuntime(Target("INSERT", "SELECT"), reader, ToolResponse.GetSuccessPayloadLengthBytes).Services;
        var error = await Assert.ThrowsAsync<SqlMcpException>(() => limited.GuardedData.ExecuteDmlAsync(sql, dryRun, default));
        Assert.Equal(ErrorCodes.SqlGuardRejected, error.ErrorCode);
        Assert.Equal(0, reader.Attempts);

        var allowed = new TargetRuntime(Target("INSERT", "SELECT", "VIEW DEFINITION"), reader, ToolResponse.GetSuccessPayloadLengthBytes).Services;
        await Assert.ThrowsAsync<InvalidOperationException>(() => allowed.GuardedData.ExecuteDmlAsync(sql, dryRun, default));
        Assert.Equal(1, reader.Attempts);
    }

    [Fact]
    public async Task DeploymentAllowsModuleBodiesButGrantsNoDirectDataOperations()
    {
        var options = Target(DeploymentPermissions);
        Assert.True(options.Policy.HasAnyDeployment);
        Assert.False(options.Policy.AllowsProcedure("dbo", "SampleProc"));
        var reader = new RejectingReader();
        var service = new TargetRuntime(options, reader, ToolResponse.GetSuccessPayloadLengthBytes).Services;
        var guard = new DdlDeploymentSqlGuard(options);
        string[] writes =
        [
            "INSERT INTO dbo.Sample (Id) VALUES (1);",
            "UPDATE dbo.Sample SET Id = 2 WHERE Id = 1;",
            "DELETE FROM dbo.Sample WHERE Id = 2;"
        ];
        var body = string.Join("\n", writes);
        Assert.Single(guard.ValidateAndBuildPlan($"CREATE PROCEDURE dbo.SampleProc AS BEGIN\n{body}\nEND;").Batches);

        foreach (var sql in writes)
        {
            var error = await Assert.ThrowsAsync<SqlMcpException>(() => service.GuardedData.ExecuteDmlAsync(sql, false, default));
            Assert.Equal(ErrorCodes.SqlGuardRejected, error.ErrorCode);
        }
        var call = await Assert.ThrowsAsync<SqlMcpException>(() =>
            service.GuardedData.ExecuteProcedureAsync("dbo.SampleProc", null, false, default));
        Assert.Equal(ErrorCodes.SqlGuardRejected, call.ErrorCode);
        Assert.Equal(0, reader.Attempts);
    }

    [Theory]
    [InlineData("V")]
    [InlineData("dbo..V")]
    [InlineData("dbo.[]")]
    public void RefreshViewRequiresAnExplicitSchemaAndView(string name)
    {
        var error = AssertRejected(Target("VIEW"), $"EXEC sys.sp_refreshview N'{name}';");
        Assert.Contains("schema.view", error.Detail);
    }

    [Theory]
    [InlineData("INSERT INTO dbo.Sample (Id) VALUES (1);")]
    [InlineData("UPDATE dbo.Sample SET Id = 2 WHERE Id = 1;")]
    [InlineData("DELETE FROM dbo.Sample WHERE Id = 2;")]
    [InlineData("EXEC dbo.SampleProc;")]
    [InlineData("TRUNCATE TABLE dbo.Sample;")]
    [InlineData("DROP TABLE dbo.Sample;")]
    [InlineData("ALTER TABLE dbo.Sample DROP COLUMN Id;")]
    public void EvenCombinedGrantsDoNotExpandTheDeploymentLanguage(string sql)
    {
        var options = Target([.. DeploymentPermissions, "INSERT", "UPDATE", "DELETE", "EXECUTE"]);
        AssertRejected(options, sql);
    }

    private static CompiledTarget Target(params string[] permissions)
    {
        var config = new V4Config
        {
            ConfigVersion = 1,
            Profiles = new()
            {
                ["custom"] = new() { Permissions = permissions, AllowedProcedures = ["dbo.SampleProc"] }
            },
            Connections = new()
            {
                ["sample"] = new()
                {
                    Server = "sample.invalid",
                    CredentialId = "unused",
                    Databases = new() { ["SampleDb"] = new() { Profile = "custom" } }
                }
            }
        };

        return Assert.Single(ConfigCompiler.Compile(config,
            Path.Combine(Path.GetTempPath(), "deployment-permissions.json")).Targets);
    }

    private static SqlMcpException AssertRejected(CompiledTarget options, string sql)
    {
        var guard = new DdlDeploymentSqlGuard(options);
        var error = Assert.Throws<SqlMcpException>(() => guard.ValidateAndBuildPlan(sql));
        Assert.Equal(ErrorCodes.DeploymentGuardRejected, error.ErrorCode);
        return error;
    }

    private static void AssertMissing(CompiledTarget options, string sql, string grant, int line = 1)
    {
        var error = AssertRejected(options, sql);
        Assert.Equal(line, error.LineNumber);
        Assert.Contains(grant, error.Detail);
    }

    private static void AssertUnpaired(CompiledTarget options, string sql)
        => Assert.Contains("Unpaired DROP", AssertRejected(options, sql).Detail);

    private sealed class RejectingReader : IWindowsCredentialReader
    {
        public int Attempts { get; private set; }

        public WindowsCredential ReadGenericCredential(string target)
        {
            Attempts++;
            throw new InvalidOperationException("Authorization must finish before credential lookup.");
        }
    }
}
