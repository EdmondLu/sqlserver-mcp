using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Features.Writes;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

// Exercise the production orchestration through DbConnection, without credentials or a SQL endpoint.
public sealed class WriteServiceTests : IDisposable
{
    private const string Insert = "INSERT dbo.Items VALUES (1)";
    private const string Original = "CREATE PROCEDURE dbo.Sample AS SELECT 1;";
    private const string Replacement = "CREATE OR ALTER PROCEDURE dbo.Sample AS SELECT 2;";
    private const string Script = "SET ANSI_NULLS ON;\nGO\n" + Replacement;
    private const string DropType = "DROP TYPE IF EXISTS dbo.ItemList;";
    private const string CreateType = "CREATE TYPE dbo.ItemList AS TABLE (Id int NOT NULL);";
    private const string AlterTable = "ALTER TABLE dbo.Items ADD Label nvarchar(50) NULL;";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"write-test-{Guid.NewGuid():N}");
    private readonly SqlServerMcpOptions _options = new()
    {
        Server = "offline.invalid", Database = "Example", ConnectionName = "test", CredentialTarget = "unused",
        Policy = new DatabasePolicy("sample", new PermissionProfile
        {
            Permissions = ["PROCEDURE", "EXECUTE", "INSERT", "TYPE", "ALTER TABLE"], AllowedProcedures = ["dbo.Sample"]
        }, []),
        Limits = new LimitOptions { CommandTimeoutSeconds = 9, LockTimeoutMs = 123 },
        Deployment = new DeploymentOptions { AllowModuleDeployment = true, AllowAdditiveTableDdl = true, WritableDatabases = ["Example"] }
    };
    private readonly RecordingConnection _db = new();

    public WriteServiceTests() => _options.Deployment.NormalizeAndValidate(_directory, ["Example"], false);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private GuardedDataService Data(Action? onBudget = null) =>
        new(_options, _db, (connection, transaction, call, token) =>
        {
            Assert.Same(_db, connection);
            Assert.Same(_db.Transaction, transaction);
            Assert.True(token.CanBeCanceled);
            Assert.Equal("Sample", call.Name);
            _db.Trace.Add("rpc");
            return Task.FromResult<(object?, object[])>((7, [new { value = 42 }]));
        }, (_, _) =>
        {
            _db.Trace.Add("budget");
            onBudget?.Invoke();
        });

    private Task<object> Deploy(bool dryRun = false, string script = Script) =>
        new DeploymentService(_options, _db, new DdlDeploymentSqlGuard(_options), db => _db.Trace.Add($"clear:{db}"))
            .DeployTsqlScriptAsync("Example", null, script, dryRun, default);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DataExecutesOnceAndChecksIdentityThenBudgetBeforeFinalizing(bool procedure, bool preview)
    {
        var result = procedure
            ? await Data().ExecuteProcedureAsync("dbo.Sample", null, preview, default)
            : await Data().ExecuteDmlAsync(Insert, preview, default);
        var json = JsonSerializer.SerializeToElement(result);
        Assert.Equal(preview, json.GetProperty("rolledBack").GetBoolean());
        Assert.Equal(procedure ? 7 : 1, json.GetProperty(procedure ? "returnCode" : "affectedRows").GetInt32());
        Assert.Equal([procedure ? "data:Execute" : "data:Insert", "begin", "setup",
            procedure ? "procedure" : "targets", procedure ? "rpc" : "dml", "recheck",
            "budget", preview ? "rollback" : "commit", "dispose"], _db.Trace);
    }

    [Fact]
    public async Task OversizedDataRollsBackAfterIdentityCheck()
    {
        var service = Data(() => throw new SqlMcpException(ErrorCodes.ResultTooLarge, "too large"));
        var failure = await Assert.ThrowsAsync<SqlMcpException>(() => service.ExecuteDmlAsync(Insert, false, default));
        Assert.Equal(ErrorCodes.ResultTooLarge, failure.ErrorCode);
        Assert.Equal(["data:Insert", "begin", "setup", "targets", "dml", "recheck", "budget", "rollback", "dispose"], _db.Trace);
    }

    [Fact]
    public async Task CancellationAtBudgetCheckPreventsCommit()
    {
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Data(cancellation.Cancel).ExecuteDmlAsync(Insert, false, cancellation.Token));
        Assert.Equal(["data:Insert", "begin", "setup", "targets", "dml", "recheck", "budget", "rollback", "dispose"], _db.Trace);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconfirmedFinalizationDiscardsDataPoolWithoutReplaying(bool preview)
    {
        _db.FailFinalization = true;
        var failure = await Assert.ThrowsAsync<SqlMcpException>(() => Data().ExecuteDmlAsync(Insert, preview, default));
        Assert.Equal(ErrorCodes.TransactionOutcomeUnknown, failure.ErrorCode);
        Assert.Equal(["data:Insert", "begin", "setup", "targets", "dml", "recheck", "budget",
            .. (preview ? Array.Empty<string>() : new[] { "commit" }), "rollback", "retire", "dispose"], _db.Trace);
    }

    [Fact]
    public async Task ReplacedTransactionSkipsBudgetAndRetiresPoolBeforeDisposal()
    {
        _db.ReplaceTransaction = true;
        var failure = await Assert.ThrowsAsync<SqlMcpException>(() =>
            Data().ExecuteProcedureAsync("dbo.Sample", null, false, default));
        Assert.Equal(ErrorCodes.TransactionOutcomeUnknown, failure.ErrorCode);
        Assert.Equal(["data:Execute", "begin", "setup", "procedure", "rpc", "recheck", "rollback", "retire", "dispose"], _db.Trace);
    }

    [Fact]
    public async Task PreviewUsesOnlyOrdinarySnapshotReadsAndNeverBacksUp()
    {
        var result = JsonSerializer.SerializeToElement(await Deploy(dryRun: true));
        Assert.Equal(["inspect:Example", "snapshot", "dispose"], _db.Trace);
        Assert.False(result.GetProperty("transactionCommitted").GetBoolean());
        Assert.Equal(1, result.GetProperty("existingModules").GetArrayLength());
        Assert.Equal(0, result.GetProperty("backupFiles").GetArrayLength());
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task DeploymentBacksUpBeforeFirstBatchThenCommitsOnceAndRechecksWithoutTransaction()
    {
        _db.BeforeBatch = () =>
        {
            var manifest = Assert.Single(Directory.GetFiles(_directory, "*.before.json", SearchOption.AllDirectories));
            using var json = JsonDocument.Parse(File.ReadAllText(manifest));
            Assert.Equal(SqlText.ComputeSha256Hex(Script), json.RootElement.GetProperty("scriptSha256").GetString());
            var backup = Assert.Single(Directory.GetFiles(_directory, "*.before.sql", SearchOption.AllDirectories));
            Assert.Contains(Original, File.ReadAllText(backup));
        };
        var result = JsonSerializer.SerializeToElement(await Deploy());
        Assert.True(result.GetProperty("transactionCommitted").GetBoolean());
        Assert.Equal(2, result.GetProperty("backupFiles").GetArrayLength());
        Assert.True(result.GetProperty("modules")[0].GetProperty("changed").GetBoolean());
        Assert.Equal(["deploy:Example", "target", "begin", "setup", "before", "set", "ddl", "recheck", "commit",
            "clear:Example", "snapshot", "dispose"], _db.Trace);
    }

    [Fact]
    public async Task TableTypeBackupIncludesKeysAndTableManifestPreservesPreDeploymentMetadata()
    {
        var script = string.Join("\nGO\n", DropType, CreateType, AlterTable);
        var result = JsonSerializer.SerializeToElement(await Deploy(script: script));
        Assert.Equal(["deploy:Example", "target", "begin", "setup", "type", "keys", "table",
            "drop-type", "create-type", "alter-table", "recheck", "commit", "clear:Example", "type", "keys", "table", "dispose"], _db.Trace);
        Assert.Equal(1, result.GetProperty("tables")[0].GetProperty("beforeColumnCount").GetInt32());
        Assert.Equal(2, result.GetProperty("tables")[0].GetProperty("afterColumnCount").GetInt32());
        Assert.Equal(1, result.GetProperty("tableTypes")[0].GetProperty("afterColumnCount").GetInt32());
        var backup = File.ReadAllText(result.GetProperty("backupFiles")[0].GetString()!);
        Assert.Contains("CREATE TYPE [dbo].[ItemList]", backup);
        Assert.Contains("PRIMARY KEY CLUSTERED ([Id] ASC)", backup);
        using var manifest = JsonDocument.Parse(File.ReadAllText(result.GetProperty("backupFiles")[1].GetString()!));
        Assert.Equal(1, manifest.RootElement.GetProperty("tables")[0].GetProperty("schemaMetadata").GetProperty("columns").GetArrayLength());
    }

    [Fact]
    public async Task FailedBackupStopsBeforeFirstBatchAndRollsBack()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "logs"), "block backup directory creation");
        await Assert.ThrowsAnyAsync<IOException>(() => Deploy());
        Assert.Equal(["deploy:Example", "target", "begin", "setup", "before", "rollback", "dispose"], _db.Trace);
    }

    [Fact]
    public async Task FailedInspectionAfterCommitPreservesBackupsAndDoesNotReplay()
    {
        _db.FailInspection = true;
        var result = JsonSerializer.SerializeToElement(await Deploy());
        Assert.True(result.GetProperty("transactionCommitted").GetBoolean());
        Assert.False(result.GetProperty("retryable").GetBoolean());
        Assert.Equal(2, result.GetProperty("backupFiles").GetArrayLength());
        Assert.Equal(["deploy:Example", "target", "begin", "setup", "before", "set", "ddl", "recheck", "commit",
            "clear:Example", "snapshot", "dispose"], _db.Trace);
    }

    [Fact]
    public async Task DeploymentIdentityChangePreventsCommitAndInspection()
    {
        _db.ReplaceTransaction = true;
        var failure = await Assert.ThrowsAsync<SqlMcpException>(() => Deploy());
        Assert.Equal(ErrorCodes.TransactionOutcomeUnknown, failure.ErrorCode);
        Assert.Equal(["deploy:Example", "target", "begin", "setup", "before", "set", "ddl", "recheck", "rollback", "dispose"], _db.Trace);
    }

    private sealed class RecordingConnection : DbConnection, IWriteConnections
    {
        internal List<string> Trace { get; } = [];
        internal DbTransaction? Transaction { get; private set; }
        internal bool ReplaceTransaction { get; set; }
        internal bool FailFinalization { get; set; }
        internal bool FailInspection { get; set; }
        internal Action? BeforeBatch { get; set; }

        public Task<DbConnection> OpenDataAsync(SqlPermission required, CancellationToken token) => Record($"data:{required}");
        public Task<DbConnection> OpenDeploymentAsync(string database, CancellationToken token) => Record($"deploy:{database}");
        public Task<DbConnection> OpenInspectionAsync(string database, CancellationToken token) => Record($"inspect:{database}");

        private Task<DbConnection> Record(string name)
        {
            Trace.Add(name);
            return Task.FromResult<DbConnection>(this);
        }

        public void RetireDataPool(DbConnection connection)
        {
            Assert.Same(this, connection);
            Trace.Add("retire");
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            Assert.Equal(IsolationLevel.ReadCommitted, isolationLevel);
            Trace.Add("begin");
            return Transaction = new RecordingTransaction(this);
        }

        protected override DbCommand CreateDbCommand() => new RecordingCommand(this);
        protected override void Dispose(bool disposing)
        {
            if (disposing) Trace.Add("dispose");
            base.Dispose(disposing);
        }

        public override string Database => "Example";
        public override ConnectionState State => ConnectionState.Open;
        public override string DataSource => "unused";
        public override string ServerVersion => "unused";
        [AllowNull] public override string ConnectionString { get; set; } = "";
        public override void Open() => throw new NotSupportedException();
        public override void Close() { }
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
    }

    private sealed class RecordingTransaction(RecordingConnection db) : DbTransaction
    {
        protected override DbConnection DbConnection => db;
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        public override void Commit() => Finish("commit");
        public override void Rollback() => Finish("rollback");
        private void Finish(string action)
        {
            db.Trace.Add(action);
            if (db.FailFinalization) throw new InvalidOperationException(action);
        }
    }

    private sealed class RecordingCommand(RecordingConnection db) : DbCommand
    {
        // Only use the driver's in-memory parameter collection. Execution is entirely simulated.
        private readonly SqlCommand _parameters = new();
        protected override DbParameterCollection DbParameterCollection => _parameters.Parameters;
        protected override DbParameter CreateDbParameter() => new SqlParameter();
        protected override DbConnection? DbConnection { get; set; } = db;
        protected override DbTransaction? DbTransaction { get; set; }
        [AllowNull] public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        public override void Prepare() => throw new NotSupportedException();
        public override void Cancel() { }
        protected override void Dispose(bool disposing)
        {
            if (disposing) _parameters.Dispose();
            base.Dispose(disposing);
        }

        public override object ExecuteScalar()
        {
            Assert.NotNull(Transaction);
            Assert.Same(db.Transaction, Transaction);
            if (CommandText.EndsWith(TransactionOutcome.ReadIdSql, StringComparison.Ordinal))
            {
                var setup = CommandText != TransactionOutcome.ReadIdSql;
                if (setup) Assert.Contains("SET LOCK_TIMEOUT 123;", CommandText);
                db.Trace.Add(setup ? "setup" : "recheck");
                return !setup && db.ReplaceTransaction ? 8L : 7L;
            }

            if (CommandText.Contains("sys.procedures")) db.Trace.Add("procedure");
            else
            {
                Assert.Contains("sys.tables", CommandText);
                db.Trace.Add("targets");
            }
            return 1;
        }

        public override int ExecuteNonQuery()
        {
            Assert.NotNull(Transaction);
            Assert.Same(db.Transaction, Transaction);
            if (CommandText.Contains("ROWCOUNT_BIG()"))
            {
                Assert.Equal(9, CommandTimeout);
                db.Trace.Add("dml");
                Parameters["@__directRows"].Value = 1L;
                return 99;
            }

            Assert.Equal(30, CommandTimeout);
            db.BeforeBatch?.Invoke();
            db.Trace.Add(CommandText.Trim() switch
            {
                "SET ANSI_NULLS ON;" => "set",
                Replacement => "ddl",
                DropType => "drop-type",
                CreateType => "create-type",
                AlterTable => "alter-table",
                _ => throw new InvalidOperationException("Unexpected batch")
            });
            return -1;
        }

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            if (CommandText.Contains("DATABASEPROPERTYEX"))
            {
                Assert.Null(Transaction);
                Assert.Equal(9, CommandTimeout);
                db.Trace.Add("target");
                return Row("Example", "READ_WRITE");
            }

            Assert.Equal(30, CommandTimeout);
            if (CommandText.Contains("sys.table_types"))
            {
                db.Trace.Add("type");
                Assert.Equal("ItemList", Parameters["@name"].Value);
                return Row("dbo", "ItemList", 42, 1, "Id", "int", (short)4, (byte)10, (byte)0,
                    false, false, "1", "1", "", "", false);
            }
            if (CommandText.Contains("@tableObjId"))
            {
                db.Trace.Add("keys");
                Assert.Equal(42, Parameters["@tableObjId"].Value);
                return Row(true, false, "CLUSTERED", "[Id] ASC");
            }
            if (CommandText.Contains("sys.tables"))
            {
                db.Trace.Add("table");
                Assert.Equal("Items", Parameters["@name"].Value);
                return Row("dbo", "Items", DateTime.UnixEpoch, DateTime.UnixEpoch,
                    Transaction is null ? "[{},{}]" : "[{}]", "[]");
            }

            Assert.Contains("sys.sql_modules", CommandText);
            Assert.Equal("dbo", Parameters["@schema"].Value);
            Assert.Equal("Sample", Parameters["@name"].Value);
            db.Trace.Add(Transaction is null ? "snapshot" : "before");
            if (Transaction is null && db.FailInspection) throw new OperationCanceledException();
            return Row("dbo", "Sample", "P", "SQL_STORED_PROCEDURE", DateTime.UnixEpoch,
                DateTime.UnixEpoch, true, true, 0, db.Trace.Contains("commit") ? Replacement : Original);
        }

        private static DbDataReader Row(params object[] values)
        {
            using var table = new DataTable();
            foreach (var value in values) table.Columns.Add($"column{table.Columns.Count}", value.GetType());
            table.Rows.Add(values);
            return table.CreateDataReader();
        }
    }
}
