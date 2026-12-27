using System.Text;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class DdlDeploymentSqlGuardTests
{
    [Fact]
    public void ValidateAndBuildPlan_AllowsDomainTableTypeAndProcedurePattern()
    {
        var guard = CreateGuard(allowAdditiveTableDdl: true);
        const string script = """
                              IF OBJECT_ID('sp_domain_PlanningJob_Run','P') IS NOT NULL
                                  DROP PROCEDURE [dbo].sp_domain_PlanningJob_Run
                              GO
                              IF EXISTS(SELECT TOP 1 1 FROM sys.types WHERE name = 'TableChangeLog_Query' AND is_table_type = 1)
                                  DROP TYPE dbo.TableChangeLog_Query
                              GO
                              CREATE TYPE TableChangeLog_Query AS TABLE(
                                  _id INT IDENTITY(1,1) PRIMARY KEY,
                                  primary_value NVARCHAR(50) NOT NULL DEFAULT ''
                              )
                              GO
                              --保留存储过程头部中文注释
                              CREATE PROCEDURE dbo.sp_domain_PlanningJob_Run(
                                  @table TableChangeLog_Query READONLY
                              )
                              AS
                              BEGIN
                                  SET NOCOUNT ON;
                                  IF OBJECT_ID('tempdb..#tmp') IS NOT NULL DROP TABLE #tmp;
                                  CREATE TABLE #tmp (id INT);
                                  DELETE FROM dbo.SomeBusinessTable WHERE 1 = 0;
                              END
                              GO
                              """;

        var plan = guard.ValidateAndBuildPlan(script);

        Assert.Equal(4, plan.Batches.Length);
        Assert.StartsWith("--保留存储过程头部中文注释", plan.Batches[3].SqlText, StringComparison.Ordinal);
        Assert.Single(plan.ModulesToSnapshot, m => m.Name == "sp_domain_PlanningJob_Run" && m.Schema == "dbo");
        Assert.Single(plan.TableTypesToSnapshot, t => t.Name == "TableChangeLog_Query" && t.Schema == "dbo");
    }

    [Fact]
    public void ValidateAndBuildPlan_AllowsAdditiveTableTriggerViewIndexAndMetadataProcs()
    {
        var guard = CreateGuard(allowAdditiveTableDdl: true);
        const string script = """
                              SET ANSI_NULLS ON;
                              SET QUOTED_IDENTIFIER ON;
                              GO
                              IF OBJECT_ID(N'ExternalAppConfig') IS NULL
                              BEGIN
                                  CREATE TABLE dbo.ExternalAppConfig (
                                      id BIGINT IDENTITY(1,1) PRIMARY KEY,
                                      app_key NVARCHAR(50) NOT NULL
                                  );
                              END
                              GO
                              IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ExternalAppConfig') AND name = N'remark')
                                  ALTER TABLE dbo.ExternalAppConfig ADD remark NVARCHAR(200) NULL CONSTRAINT DF_ExternalAppConfig_remark DEFAULT (N'');
                              ALTER TABLE dbo.ExternalAppConfig DROP CONSTRAINT IF EXISTS DF_ExternalAppConfig_remark;
                              CREATE NONCLUSTERED INDEX IX_ExternalAppConfig_app_key ON dbo.ExternalAppConfig(app_key);
                              EXEC sys.sp_addextendedproperty
                                  @name = N'MS_Description',
                                  @value = N'第三方应用配置',
                                  @level0type = N'SCHEMA', @level0name = N'dbo',
                                  @level1type = N'TABLE', @level1name = N'ExternalAppConfig';
                              GO
                              CREATE OR ALTER VIEW dbo.vwp_ExternalAppConfig
                              AS
                              SELECT id, app_key, remark FROM dbo.ExternalAppConfig;
                              GO
                              EXEC sys.sp_refreshview N'dbo.vwp_ExternalAppConfig';
                              GO
                              CREATE OR ALTER TRIGGER dbo.trg_ExternalAppConfig_Audit
                              ON dbo.ExternalAppConfig
                              AFTER INSERT, UPDATE
                              AS
                              BEGIN
                                  SET NOCOUNT ON;
                              END
                              GO
                              """;

        var plan = guard.ValidateAndBuildPlan(script);

        Assert.Equal(6, plan.Batches.Length);
        Assert.True(plan.HasExplicitAnsiNullsOn);
        Assert.True(plan.HasExplicitQuotedIdentifierOn);
        Assert.Contains(plan.TablesToSnapshot, t => t.Name == "ExternalAppConfig");
        Assert.Contains(plan.ModulesToSnapshot, m => m.Kind == DdlTargetKind.View && m.Name == "vwp_ExternalAppConfig");
        Assert.Contains(plan.ModulesToSnapshot, m => m.Kind == DdlTargetKind.Trigger && m.Name == "trg_ExternalAppConfig_Audit");
    }

    [Theory]
    [InlineData("V")]
    [InlineData("[dbo].[V]")]
    public void RefreshViewWithoutPolicy_AllowsOneOrTwoPartNames(string target)
    {
        var guard = CreateGuard(allowAdditiveTableDdl: true);
        var plan = guard.ValidateAndBuildPlan($"EXEC sys.sp_refreshview N'{target}';");
        var view = Assert.Single(plan.ModulesToSnapshot);
        Assert.Equal(("dbo", "V"), (view.Schema, view.Name));
    }

    [Fact]
    public void ValidateAndBuildPlan_AllowsTopLevelSetNocountOnAndStillRejectsDangerousSetOptions()
    {
        var guard = CreateGuard(allowAdditiveTableDdl: true);
        const string validScript = """
                                    SET NOCOUNT ON;
                                    GO
                                    SET ANSI_NULLS ON;
                                    SET QUOTED_IDENTIFIER ON;
                                    SET NOCOUNT ON;
                                    GO
                                    CREATE OR ALTER PROCEDURE dbo.sp_with_top_nocount
                                    AS
                                    BEGIN
                                        SET NOCOUNT ON;
                                        SELECT 1 AS ok;
                                    END
                                    GO
                                    """;

        var plan = guard.ValidateAndBuildPlan(validScript);

        Assert.Equal(3, plan.Batches.Length);
        Assert.True(plan.HasExplicitAnsiNullsOn);
        Assert.True(plan.HasExplicitQuotedIdentifierOn);
        Assert.Contains("SET NoCount ON", plan.Batches[0].StatementKinds);
        Assert.Contains("SET NoCount ON", plan.Batches[1].StatementKinds);

        foreach (var badSet in new[]
        {
            "SET NOCOUNT OFF;\r\nGO\r\nCREATE OR ALTER PROCEDURE dbo.sp_bad AS SELECT 1;",
            "SET ARITHABORT ON;\r\nGO\r\nCREATE OR ALTER PROCEDURE dbo.sp_bad AS SELECT 1;",
            "SET XACT_ABORT ON;\r\nGO\r\nCREATE OR ALTER PROCEDURE dbo.sp_bad AS SELECT 1;",
            "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;\r\nGO\r\nCREATE OR ALTER PROCEDURE dbo.sp_bad AS SELECT 1;"
        })
        {
            var ex = Assert.Throws<SqlMcpException>(() => guard.ValidateAndBuildPlan(badSet));
            Assert.Equal(ErrorCodes.DeploymentGuardRejected, ex.ErrorCode);
        }
    }

    [Theory]
    [InlineData("IF OBJECT_ID('dbo.sp_only_drop', 'P') IS NOT NULL DROP PROCEDURE dbo.sp_only_drop;", "Unpaired DROP PROCEDURE")]
    [InlineData("DROP TYPE IF EXISTS dbo.TABLE_orphan;", "Unpaired DROP TYPE")]
    [InlineData("DROP PROCEDURE dbo.sp_unconditional;\r\nGO\r\nCREATE PROCEDURE dbo.sp_unconditional AS SELECT 1;", "IF EXISTS")]
    [InlineData("DROP TABLE dbo.ExternalAppConfig;", "DROP TABLE")]
    [InlineData("IF OBJECT_ID('dbo.ExternalAppConfig') IS NOT NULL DROP TABLE dbo.ExternalAppConfig;", "DROP TABLE")]
    [InlineData("TRUNCATE TABLE dbo.ExternalAppConfig;", "TRUNCATE TABLE")]
    [InlineData("ALTER TABLE dbo.ExternalAppConfig DROP COLUMN remark;", "DROP COLUMN")]
    [InlineData("ALTER TABLE dbo.ExternalAppConfig DROP DF_LegacyAmbiguous;", "DROP NOTSPECIFIED")]
    [InlineData("UPDATE dbo.ExternalAppConfig SET remark = N'x';", "UpdateStatement")]
    [InlineData("INSERT INTO dbo.ExternalAppConfig(app_key) VALUES (N'k');", "InsertStatement")]
    [InlineData("DELETE FROM dbo.ExternalAppConfig;", "DeleteStatement")]
    [InlineData("EXEC dbo.sp_ExternalApi_Save @sAppCode = 'AppDb';", "forbidden")]
    [InlineData("EXEC(N'DROP TABLE dbo.ExternalAppConfig');", "forbidden")]
    [InlineData("EXEC sys.sp_refreshview N'.V';", "Object literal")]
    [InlineData("EXEC sys.sp_refreshview N'V.';", "Object literal")]
    [InlineData("EXEC sys.sp_refreshview N'dbo. .V';", "Object literal")]
    [InlineData("USE master;\r\nGO\r\nCREATE OR ALTER VIEW dbo.vw_x AS SELECT 1 AS c;", "UseStatement")]
    [InlineData("GRANT SELECT ON dbo.ExternalAppConfig TO public;", "GrantStatement")]
    [InlineData("CREATE TABLE OtherDb.dbo.tbl_cross (id INT PRIMARY KEY);", "Cross-database")]
    [InlineData("IF OBJECT_ID('OtherDb.dbo.sp_cross', 'P') IS NOT NULL DROP PROCEDURE dbo.sp_cross;\r\nGO\r\nCREATE PROCEDURE dbo.sp_cross AS SELECT 1;", "Cross-database")]
    [InlineData("CREATE OR ALTER PROCEDURE tSQLt.test_case AS SELECT 1;", "allowedSchemas")]
    [InlineData("SET QUOTED_IDENTIFIER OFF;\r\nGO\r\nCREATE OR ALTER PROCEDURE dbo.sp_bad AS SELECT 1;", "Error 1934")]
    [InlineData("CREATE TRIGGER trg_db_ddl ON DATABASE FOR DROP_TABLE AS BEGIN SET NOCOUNT ON; END", "DDL triggers")]
    [InlineData("IF EXISTS(SELECT 1 FROM dbo.ExternalAppConfig) DROP PROCEDURE dbo.sp_x;\r\nGO\r\nCREATE PROCEDURE dbo.sp_x AS SELECT 1;", "metadata views")]
    public void ValidateAndBuildPlan_RejectsDangerousOrInvalidTopLevelConstructs(string badSql, string expectedReasonSubstring)
    {
        var guard = CreateGuard(allowAdditiveTableDdl: true);

        var ex = Assert.Throws<SqlMcpException>(() => guard.ValidateAndBuildPlan(badSql));

        Assert.Equal(ErrorCodes.DeploymentGuardRejected, ex.ErrorCode);
        Assert.Contains(expectedReasonSubstring, ex.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("CREATE OR ALTER PROCEDURE OtherDb.dbo.sp_cross AS SELECT 1;")]
    [InlineData("CREATE OR ALTER VIEW dbo.vw_repeat AS SELECT 1 AS a;\r\nGO 2")]
    public void ValidateAndBuildPlan_RejectsSyntaxLevelThreePartProcAndBatchRepeatCount(string invalidSyntaxSql)
    {
        var guard = CreateGuard(allowAdditiveTableDdl: true);

        var ex = Assert.Throws<SqlMcpException>(() => guard.ValidateAndBuildPlan(invalidSyntaxSql));

        Assert.Equal(ErrorCodes.SqlParseFailed, ex.ErrorCode);
    }

    [Fact]
    public void ValidateAndBuildPlan_BlocksTableDdlWhenAllowAdditiveTableDdlIsFalse()
    {
        var moduleOnlyGuard = CreateGuard(allowAdditiveTableDdl: false);

        var ex = Assert.Throws<SqlMcpException>(() =>
            moduleOnlyGuard.ValidateAndBuildPlan("CREATE TABLE dbo.NewTbl (id INT PRIMARY KEY);"));

        Assert.Equal(ErrorCodes.DeploymentGuardRejected, ex.ErrorCode);
        Assert.Contains("allowAdditiveTableDdl=false", ex.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SqlFileTextDecoder_AutoDetectsUtf8BomUtf8AndGb18030()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gb18030 = Encoding.GetEncoding(54936);
        var sample = "-- 领料交期校验\r\nCREATE OR ALTER PROCEDURE dbo.sp_encoding_test AS SELECT N'中文正常' AS msg;";

        var tempDir = Path.Combine(Path.GetTempPath(), $"sqlmcp-enc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var utf8BomPath = Path.Combine(tempDir, "utf8bom.sql");
            var utf8NoBomPath = Path.Combine(tempDir, "utf8nobom.sql");
            var gbkPath = Path.Combine(tempDir, "gbk.sql");
            var binaryPath = Path.Combine(tempDir, "binary.sql");

            await File.WriteAllTextAsync(utf8BomPath, sample, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            await File.WriteAllBytesAsync(utf8NoBomPath, new UTF8Encoding(false).GetBytes(sample));
            await File.WriteAllBytesAsync(gbkPath, gb18030.GetBytes(sample));
            await File.WriteAllBytesAsync(binaryPath, [0x4D, 0x5A, 0x00, 0x90]);

            var r1 = await SqlFileTextDecoder.ReadSqlFileAsync(utf8BomPath, CancellationToken.None);
            var r2 = await SqlFileTextDecoder.ReadSqlFileAsync(utf8NoBomPath, CancellationToken.None);
            var r3 = await SqlFileTextDecoder.ReadSqlFileAsync(gbkPath, CancellationToken.None);

            Assert.Equal("utf-8-bom", r1.EncodingName);
            Assert.Equal(sample, r1.Text);
            Assert.Equal("utf-8", r2.EncodingName);
            Assert.Equal(sample, r2.Text);
            Assert.Equal("gb18030", r3.EncodingName);
            Assert.Equal(sample, r3.Text);

            var binEx = await Assert.ThrowsAsync<SqlMcpException>(() =>
                SqlFileTextDecoder.ReadSqlFileAsync(binaryPath, CancellationToken.None));
            Assert.Equal(ErrorCodes.SqlParseFailed, binEx.ErrorCode);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static DdlDeploymentSqlGuard CreateGuard(bool allowAdditiveTableDdl)
    {
        var options = new SqlServerMcpOptions
        {
            Server = "dev-sql.example,1433",
            Database = "AppDb_Dev",
            AllowedDatabases = ["AppDb_Dev", "AppDb_Archive", "AppDb_Test"],
            CredentialTarget = "sqlserver-mcp/AppDb_Dev",
            Deployment = new DeploymentOptions
            {
                AllowModuleDeployment = true,
                AllowAdditiveTableDdl = allowAdditiveTableDdl,
                WritableDatabases = ["AppDb_Dev", "AppDb_Test"],
                AllowedSchemas = ["dbo"]
            }
        };
        options.Deployment.NormalizeAndValidate(Path.GetTempPath(), options.GetEffectiveAllowedDatabases(), false);
        return new DdlDeploymentSqlGuard(options);
    }
}
