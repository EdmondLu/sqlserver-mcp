using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class ReadonlySqlGuardTests
{
    [Fact]
    public void Rejections_ExplainDatabaseQualifiersAndTempCleanupWithoutRelaxingPolicy()
    {
        var guard = new ReadonlySqlGuard(CreateOptions());
        var qualified = Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyQuery("SELECT * FROM SampleDb.dbo.Items;"));
        Assert.Contains("schema.object", qualified.Hint);
        Assert.Contains("当前库请去掉库名前缀", qualified.Hint);
        Assert.Contains("database", qualified.Hint);
        Assert.NotNull(qualified.ErrorDetails);

        var batchQualified = Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyBatch("SELECT * FROM SampleDb.dbo.Items;"));
        Assert.Contains("当前库请去掉库名前缀", batchQualified.Hint);
        Assert.Contains("database", batchQualified.Hint);

        var cleanup = Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyBatch("SELECT 1 AS id INTO #items; SELECT * FROM #items; DROP TABLE #items;"));
        Assert.Contains("Omit DROP", cleanup.Hint);
    }

    [Theory]
    [InlineData("SELECT TOP 10 A.id FROM dbo.TableA A LEFT JOIN dbo.TableB B ON B.id=A.id ORDER BY A.id DESC;")]
    [InlineData("WITH x AS (SELECT TOP 100 A.id FROM dbo.TableA A) SELECT A.id FROM x A;")]
    [InlineData("SELECT N'UPDATE dbo.TableA SET name = N''x''' AS sample_text;")]
    [InlineData("SELECT * FROM sys.dm_db_partition_stats;")]
    [InlineData("SELECT * FROM sys.dm_exec_describe_first_result_set(N'SELECT 1 AS id', NULL, 0);")]
    public void ValidateReadonlyQuery_AllowsExpectedSelects(string sql)
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        guard.ValidateReadonlyQuery(sql);
    }

    [Theory]
    [InlineData("UPDATE dbo.TableA SET name = N'x';")]
    [InlineData("DELETE FROM dbo.TableA;")]
    [InlineData("EXEC dbo.SomeProcedure;")]
    [InlineData("WAITFOR DELAY '00:00:10';")]
    [InlineData("SELECT * INTO dbo.NewTable FROM dbo.TableA;")]
    [InlineData("USE OtherDb; SELECT * FROM dbo.TableA;")]
    [InlineData("SELECT * FROM OtherDb.dbo.TableA;")]
    [InlineData("SELECT * FROM sys.dm_exec_requests;")]
    [InlineData("SELECT * FROM OPENROWSET(BULK 'C:\\secret.txt', SINGLE_CLOB) AS contents;")]
    [InlineData("SELECT * FROM OPENDATASOURCE('MSOLEDBSQL', 'Server=remote;Trusted_Connection=yes;').SampleDb.dbo.TableA;")]
    [InlineData("SELECT * FROM ##items;")]
    public void ValidateReadonlyQuery_RejectsBlockedSql(string sql)
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        var ex = Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyQuery(sql));

        Assert.Contains(ex.ErrorCode, new[] { ErrorCodes.SqlGuardRejected, ErrorCodes.SqlParseFailed });
    }

    [Fact]
    public void ValidateReadonlyQuery_AllowsGuardedOpenQueryWithJoinsAliasesAndUnicode()
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        guard.ValidateReadonlyQuery(
            """
            SELECT RemoteRows.*,
                [本地单号]=LocalHeader.document_no,
                [本地明细ID]=CONVERT(NVARCHAR(30),LocalDetail.id),
                [本地物料]=LocalDetail.item_code
            FROM OPENQUERY(RemoteSqlServer,'
                SELECT [远程单号]=RemoteHeader.document_no,
                    [远程明细GUID]=CONVERT(NVARCHAR(36),RemoteDetail.detail_guid),
                    [卷号]=RemoteDetail.roll_no,
                    [远程物料]=RemoteDetail.item_code,
                    [远程数量]=RemoteDetail.quantity,
                    [本地明细ID]=CONVERT(NVARCHAR(30),RemoteDetail.local_detail_id)
                FROM dbo.RemoteHeader
                JOIN dbo.RemoteDetail ON RemoteDetail.header_guid=RemoteHeader.header_guid
                LEFT JOIN dbo.RemoteNotice ON RemoteNotice.detail_guid=RemoteDetail.source_detail_guid
                WHERE RemoteHeader.document_no=N''DOC-001''
            ') RemoteRows
            LEFT JOIN dbo.LocalDetail ON LocalDetail.id=RemoteRows.[本地明细ID]
                AND RemoteRows.[本地明细ID]<>N'0'
            LEFT JOIN dbo.LocalHeader ON LocalHeader.id=LocalDetail.header_id
            ORDER BY RemoteRows.[卷号],RemoteRows.[远程明细GUID],LocalDetail.id;
            """);
    }

    [Theory]
    [InlineData("SELECT * FROM OPENQUERY(RemoteServer, 'UPDATE dbo.Items SET value = 1;');")]
    [InlineData("SELECT * FROM OPENQUERY(RemoteServer, 'EXEC dbo.ChangeItems;');")]
    [InlineData("SELECT * FROM OPENQUERY(RemoteServer, 'SELECT * INTO dbo.CopiedItems FROM dbo.Items;');")]
    [InlineData("SELECT * FROM OPENQUERY(RemoteServer, 'SELECT 1; SELECT 2;');")]
    [InlineData("SELECT * FROM OPENQUERY(RemoteServer, 'SELECT * FROM OtherDb.dbo.Items;');")]
    [InlineData("SELECT * FROM OPENQUERY(RemoteServer, 'SELECT * FROM OPENQUERY(RemoteServer2, ''SELECT 1'');');")]
    [InlineData("SELECT * FROM OPENQUERY(RemoteServer, 'SELECT * FROM OPENROWSET(BULK ''C:\\secret.txt'', SINGLE_CLOB) AS contents;');")]
    public void ValidateReadonlyQuery_RejectsUnsafeOpenQueryText(string sql)
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        var ex = Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyQuery(sql));

        Assert.Equal(ErrorCodes.SqlGuardRejected, ex.ErrorCode);
        Assert.Contains("OPENQUERY remote query is not allowed", ex.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateShowplanQuery_UsesSameReadonlyRules()
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        guard.ValidateShowplanQuery("SELECT TOP 1 A.id FROM dbo.TableA A;");
        var ex = Assert.Throws<SqlMcpException>(() => guard.ValidateShowplanQuery("EXEC dbo.SomeProcedure;"));

        Assert.Equal(ErrorCodes.SqlGuardRejected, ex.ErrorCode);
    }

    [Fact]
    public void ValidateReadonlyQuery_RejectsSequenceAdvancement()
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        var ex = Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyQuery(
            "SELECT NEXT VALUE FOR dbo.PersistentSequence AS id;"));

        Assert.Equal(ErrorCodes.SqlGuardRejected, ex.ErrorCode);
        Assert.Contains("persistent side effects", ex.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateReadonlyBatch_AllowsOnlyTempWritesAndFinalSelect()
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        guard.ValidateReadonlyBatch(
            """
            DECLARE @minimum INT = 1;
            CREATE TABLE #items (id INT NOT NULL);
            INSERT INTO #items (id)
            SELECT A.id FROM dbo.TableA A WHERE A.id >= @minimum;
            SELECT id FROM #items ORDER BY id;
            """);
    }

    [Fact]
    public void ValidateReadonlyBatch_AllowsLocalVariablesTempMutationsAndMultipleResults()
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        guard.ValidateReadonlyBatch(
            """
            DECLARE @minimum INT = 1;
            SET @minimum = @minimum + 1;
            CREATE TABLE #items (id INT NOT NULL, label NVARCHAR(50) NULL);
            INSERT INTO #items (id, label) VALUES (1, N'UPDATE dbo.Real SET x=1'), (2, N'keep');
            UPDATE i SET label = N'changed' FROM #items AS i WHERE id = @minimum;
            SELECT id, label FROM #items ORDER BY id;
            DELETE i FROM #items AS i WHERE id < @minimum;
            WITH remaining AS (SELECT id FROM #items)
            SELECT id FROM remaining ORDER BY id;
            """);
    }

    [Fact]
    public void ValidateReadonlyBatch_AllowsCommentsAndKeywordsInsideStrings()
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        guard.ValidateReadonlyBatch(
            """
            -- EXEC dbo.Danger; UPDATE dbo.Real SET value = 1;
            DECLARE @text nvarchar(200) = N'DELETE FROM dbo.Real; BEGIN TRAN;';
            CREATE TABLE #messages(value nvarchar(200));
            INSERT INTO #messages(value) VALUES (@text);
            SELECT value FROM #messages; /* DROP TABLE dbo.Real; */
            """);
    }

    [Theory]
    [InlineData("INSERT INTO dbo.TableA(id) SELECT 1; SELECT 1;")]
    [InlineData("EXEC dbo.SomeProcedure; SELECT 1;")]
    [InlineData("CREATE TABLE dbo.RealTable(id INT); SELECT 1;")]
    [InlineData("UPDATE dbo.TableA SET id=2; SELECT 1;")]
    [InlineData("DELETE FROM dbo.TableA; SELECT 1;")]
    [InlineData("BEGIN TRANSACTION; SELECT 1; ROLLBACK TRANSACTION;")]
    [InlineData("SET NOCOUNT ON; SELECT 1;")]
    [InlineData("SELECT * FROM OPENQUERY(RemoteServer, 'SELECT 1');")]
    [InlineData("DROP TABLE #items; SELECT 1;")]
    [InlineData("DECLARE @sql nvarchar(max)=N'SELECT 1'; EXEC(@sql); SELECT 1;")]
    [InlineData("CREATE TABLE #items(id int); INSERT INTO #items EXEC dbo.SomeProcedure; SELECT 1;")]
    [InlineData("CREATE TABLE #items(id int); UPDATE t SET id=2 FROM dbo.TableA AS a CROSS APPLY (SELECT id FROM #items AS t) AS nested; SELECT 1;")]
    [InlineData("CREATE TABLE #items(id int); INSERT INTO #items VALUES(1); UPDATE #items SET id=2 OUTPUT inserted.id INTO dbo.Audit; SELECT 1;")]
    [InlineData("SELECT NEXT VALUE FOR dbo.PersistentSequence AS id;")]
    [InlineData("WITH changed AS (SELECT id FROM dbo.TableA) UPDATE dbo.TableA SET id=2; SELECT 1;")]
    [InlineData("SELECT 1; GO SELECT 2;")]
    public void ValidateReadonlyBatch_RejectsBusinessWritesAndUnsupportedStatements(string sql)
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        var ex = Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyBatch(sql));

        Assert.Contains(ex.ErrorCode, new[] { ErrorCodes.SqlGuardRejected, ErrorCodes.SqlParseFailed });
    }

    [Theory]
    [InlineData("CREATE TABLE ##items(id int); SELECT id FROM ##items;")]
    [InlineData("CREATE TABLE [##items](id int); SELECT id FROM [##items];")]
    [InlineData("SELECT id FROM ##items;")]
    [InlineData("SELECT 1 AS id INTO ##items; SELECT id FROM ##items;")]
    [InlineData("INSERT INTO ##items(id) VALUES(1); SELECT id FROM ##items;")]
    [InlineData("UPDATE ##items SET id=2; SELECT id FROM ##items;")]
    [InlineData("UPDATE g SET id=2 FROM ##items AS g; SELECT id FROM ##items;")]
    [InlineData("DELETE FROM ##items; SELECT 1;")]
    [InlineData("DELETE g FROM ##items AS g; SELECT 1;")]
    [InlineData("CREATE TABLE #items(id int); UPDATE #items SET id=2 OUTPUT inserted.id INTO ##audit; SELECT id FROM #items;")]
    public void ValidateReadonlyBatch_RejectsGlobalTempObjectsBeforeConnecting(string sql)
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        var ex = Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyBatch(sql));

        Assert.Equal(ErrorCodes.SqlGuardRejected, ex.ErrorCode);
    }

    [Fact]
    public void ValidateReadonlyBatch_AllowsTempIndexAndTableVariablesAndUpTo150Statements()
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        guard.ValidateReadonlyBatch(
            """
            DECLARE @items TABLE (id INT NOT NULL PRIMARY KEY, label NVARCHAR(50) NULL);
            INSERT INTO @items (id, label) VALUES (1, N'one'), (2, N'two');
            UPDATE @items SET label = N'updated' WHERE id = 1;
            UPDATE t SET label = N'aliased' FROM @items AS t WHERE t.id = 2;
            DELETE FROM @items WHERE id = 99;
            DELETE t FROM @items AS t WHERE t.id = 98;
            CREATE TABLE #work (id INT NOT NULL, label NVARCHAR(50) NULL);
            CREATE NONCLUSTERED INDEX IX_work_id ON #work (id) INCLUDE (label);
            INSERT INTO #work (id, label) OUTPUT inserted.id, inserted.label INTO @items SELECT id, label FROM @items;
            SELECT id, label FROM @items ORDER BY id;
            """);

        var stmts150 = string.Join("\n", Enumerable.Range(1, 149).Select(i => $"DECLARE @v{i} INT = {i};")) + "\nSELECT 1 AS ok;";
        guard.ValidateReadonlyBatch(stmts150);

        var stmts151 = string.Join("\n", Enumerable.Range(1, 150).Select(i => $"DECLARE @v{i} INT = {i};")) + "\nSELECT 1 AS ok;";
        var tooMany = Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyBatch(stmts151));
        Assert.Equal(ErrorCodes.SqlGuardRejected, tooMany.ErrorCode);
        Assert.Contains("1..150", tooMany.Detail);
    }

    [Theory]
    [InlineData("CREATE INDEX IX_real ON dbo.TableA (id); SELECT 1;")]
    [InlineData("CREATE INDEX IX_global ON ##items (id); SELECT 1;")]
    [InlineData("DECLARE @t TABLE (id INT); UPDATE dbo.TableA SET id = 2 FROM dbo.TableA JOIN @t AS t ON dbo.TableA.id = t.id; SELECT 1;")]
    [InlineData("DECLARE @t TABLE (id INT); DELETE r FROM dbo.TableA AS r JOIN @t AS t ON r.id = t.id; SELECT 1;")]
    [InlineData("DECLARE @t TABLE (id INT); IF EXISTS(SELECT 1 FROM @t) SELECT 1; ELSE SELECT 2;")]
    public void ValidateReadonlyBatch_RejectsRealTableIndexesAndUnsafeTableVariableMutations(string sql)
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        var ex = Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyBatch(sql));
        Assert.Equal(ErrorCodes.SqlGuardRejected, ex.ErrorCode);
    }

    [Fact]
    public void ValidateReadonlyBatch_RejectsBatchWithoutResultSet()
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        var ex = Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyBatch(
            "CREATE TABLE #items(id int); INSERT INTO #items VALUES(1);"));

        Assert.Equal(ErrorCodes.SqlGuardRejected, ex.ErrorCode);
        Assert.NotNull(ex.ErrorDetails);
        Assert.Contains("At least one SELECT", ex.Detail, StringComparison.Ordinal);
    }

    private static SqlServerMcpOptions CreateOptions()
    {
        return new SqlServerMcpOptions
        {
            Server = "localhost,1433",
            Database = "SampleDb",
            CredentialTarget = "sqlserver-mcp/SampleDb",
            Security = new SecurityOptions
            {
                AllowDmvQueries = true,
                AllowServerLevelDmv = false,
                AllowCrossDatabase = false,
                AllowSystemDatabases = false
            }
        };
    }
}
