using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

    public async Task<object> DeployTsqlScriptAsync(
        string database,
        string? filePath,
        string? script,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var targetDatabase = _options.ResolveWritableDatabase(database);
        var hasFilePath = !string.IsNullOrWhiteSpace(filePath);
        var hasScript = !string.IsNullOrWhiteSpace(script);
        if (hasFilePath == hasScript)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Specify exactly one of 'filePath' or 'script'.",
                $"filePathProvided={hasFilePath}, scriptProvided={hasScript}",
                "Pass an absolute local .sql path in 'filePath' or inline T-SQL text in 'script'.");
        }

        string scriptText;
        string sourceKind;
        string? resolvedFilePath = null;
        string encodingName;
        if (hasFilePath)
        {
            var decoded = await SqlFileTextDecoder.ReadSqlFileAsync(filePath!, cancellationToken, MaxCompareFileBytes);
            scriptText = decoded.Text;
            resolvedFilePath = decoded.FullPath;
            encodingName = decoded.EncodingName;
            sourceKind = "file";
        }
        else
        {
            scriptText = script!;
            if (Encoding.UTF8.GetByteCount(scriptText) > MaxCompareFileBytes)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "Inline T-SQL script exceeds maximum allowed size.",
                    $"Maximum size is {MaxCompareFileBytes} bytes.");
            }

            encodingName = "inline-utf16";
            sourceKind = "inline";
        }

        var scriptSha256 = ComputeSha256Hex(scriptText);
        var plan = _deploymentGuard.ValidateAndBuildPlan(scriptText);

        if (dryRun)
        {
            await using var readOnlyConn = await _connectionFactory.OpenConnectionAsync(targetDatabase, cancellationToken);
            var dryBeforeModules = await ReadModuleSnapshotsAsync(readOnlyConn, transaction: null, plan.ModulesToSnapshot, cancellationToken);
            var dryBeforeTypes = await ReadTableTypeSnapshotsAsync(readOnlyConn, transaction: null, plan.TableTypesToSnapshot, cancellationToken);
            var dryBeforeTables = await ReadTableSummarySnapshotsAsync(readOnlyConn, transaction: null, plan.TablesToSnapshot, cancellationToken);

            return new
            {
                ok = true,
                dryRun = true,
                transactionCommitted = false,
                database = targetDatabase,
                source = new
                {
                    kind = sourceKind,
                    filePath = resolvedFilePath,
                    encoding = encodingName,
                    scriptSha256
                },
                sessionOptions = new
                {
                    ansiNulls = true,
                    quotedIdentifier = true,
                    explicitAnsiNullsInScript = plan.HasExplicitAnsiNullsOn,
                    explicitQuotedIdentifierInScript = plan.HasExplicitQuotedIdentifierOn
                },
                batchCount = plan.Batches.Length,
                batches = plan.Batches.Select(b => new
                {
                    b.BatchIndex,
                    b.StartLine,
                    b.StatementKinds,
                    targets = b.TouchedTargets.Select(t => new { kind = t.Kind.ToString(), t.Schema, t.Name, t.ParentName }).ToArray()
                }).ToArray(),
                existingModules = dryBeforeModules.Values.Select(FormatModuleSnapshotSummary).ToArray(),
                existingTableTypes = dryBeforeTypes.Values.Select(FormatTableTypeSnapshotSummary).ToArray(),
                existingTables = dryBeforeTables.Values.Select(FormatTableSnapshotSummary).ToArray(),
                backupFiles = Array.Empty<string>(),
                summary = $"Dry-run AST guard and target inspection passed for {plan.Batches.Length} batch(es) on '{targetDatabase}'."
            };
        }

        await using var connection = await _connectionFactory.OpenReadWriteConnectionAsync(targetDatabase, cancellationToken);
        await EnsureDatabaseReadWriteAtEngineAsync(connection, targetDatabase, cancellationToken);

        var totalStopwatch = Stopwatch.StartNew();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        Dictionary<string, ModuleSnapshotData> beforeModules;
        Dictionary<string, TableTypeSnapshotData> beforeTypes;
        Dictionary<string, TableSummarySnapshotData> beforeTables;
        string[] backupFiles = [];
        var executedBatches = new List<object>(plan.Batches.Length);
        DdlBatchPlan? activeBatch = null;
        try
        {
            var setup = $"SET LOCK_TIMEOUT {_options.Limits.LockTimeoutMs}; SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON;";
            await using var state = CreateTransactionalCommand(connection, transaction, setup + TransactionOutcome.ReadIdSql);
            if (await state.ExecuteScalarAsync(cancellationToken) is not long transactionId)
                throw new SqlMcpException(ErrorCodes.DeploymentGuardRejected, "A committable local transaction is required.");

            beforeModules = await ReadModuleSnapshotsAsync(connection, transaction, plan.ModulesToSnapshot, cancellationToken);
            beforeTypes = await ReadTableTypeSnapshotsAsync(connection, transaction, plan.TableTypesToSnapshot, cancellationToken);
            beforeTables = await ReadTableSummarySnapshotsAsync(connection, transaction, plan.TablesToSnapshot, cancellationToken);

            backupFiles = await WritePreDeploymentBackupsAsync(
                targetDatabase,
                resolvedFilePath,
                encodingName,
                scriptSha256,
                beforeModules,
                beforeTypes,
                beforeTables,
                cancellationToken);

            foreach (var batch in plan.Batches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batchWatch = Stopwatch.StartNew();
                activeBatch = batch;
                await using var batchCmd = CreateTransactionalCommand(connection, transaction, batch.SqlText);
                await batchCmd.ExecuteNonQueryAsync(cancellationToken);
                activeBatch = null;
                batchWatch.Stop();
                executedBatches.Add(new
                {
                    batch.BatchIndex,
                    batch.StartLine,
                    batch.StatementKinds,
                    targets = batch.TouchedTargets.Select(t => t.QualifiedName).ToArray(),
                    elapsedMs = batchWatch.ElapsedMilliseconds
                });
            }

            state.CommandText = TransactionOutcome.ReadIdSql;
            if (transaction.Connection is null || !transactionId.Equals(await state.ExecuteScalarAsync(cancellationToken)))
                throw TransactionOutcome.Changed(ErrorCodes.DeploymentGuardRejected);

            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (SqlException ex) when (activeBatch is not null)
        {
            var failure = await TransactionOutcome.TryRollbackAsync(transaction);
            var fileLine = ex.LineNumber > 0 ? activeBatch.StartLine + ex.LineNumber - 1 : activeBatch.StartLine;
            var batchError = new SqlMcpException(
                TransactionOutcome.Classify(ex),
                $"Batch {activeBatch.BatchIndex}/{plan.Batches.Length} failed: {ex.Message}",
                $"SQL Error {ex.Number} at file line {fileLine} (batch {activeBatch.BatchIndex} line {ex.LineNumber}): {ex.Message}",
                failure is null ? "The deployment transaction was rolled back. Review the reported SQL error." : null,
                ex,
                ex.Number,
                fileLine,
                errorDetails: new
                {
                    stage = "batch_execution",
                    failedBatchIndex = activeBatch.BatchIndex,
                    totalBatches = plan.Batches.Length,
                    batchStartLine = activeBatch.StartLine,
                    batchLineNumber = ex.LineNumber,
                    fileLineNumber = fileLine,
                    statementKinds = activeBatch.StatementKinds,
                    transactionRolledBack = failure is null ? true : (bool?)null,
                    backupFiles
                });
            throw failure is null ? batchError : TransactionOutcome.Unknown("rollback", batchError, failure);
        }
        catch (Exception ex)
        {
            await TransactionOutcome.RollbackAsync(transaction, ex);
            throw;
        }

        return await CommitAndInspectDeploymentAsync(transaction, targetDatabase, scriptSha256, backupFiles, async () =>
        {
            totalStopwatch.Stop();
            ClearDatabaseMetadataCaches(targetDatabase);
            var afterModules = await ReadModuleSnapshotsAsync(connection, transaction: null, plan.ModulesToSnapshot, cancellationToken);
            var afterTypes = await ReadTableTypeSnapshotsAsync(connection, transaction: null, plan.TableTypesToSnapshot, cancellationToken);
            var afterTables = await ReadTableSummarySnapshotsAsync(connection, transaction: null, plan.TablesToSnapshot, cancellationToken);

            var moduleResults = plan.ModulesToSnapshot.Select(target =>
            {
                var key = $"{target.Schema}.{target.Name}";
                beforeModules.TryGetValue(key, out var before);
                afterModules.TryGetValue(key, out var after);
                return new
                {
                    kind = target.Kind.ToString(),
                    schema = target.Schema,
                    name = target.Name,
                    existedBefore = before is not null,
                    existsAfter = after is not null,
                    changed = before?.Sha256 != after?.Sha256,
                    beforeSha256 = before?.Sha256,
                    afterSha256 = after?.Sha256,
                    beforeUsesAnsiNulls = before?.UsesAnsiNulls,
                    afterUsesAnsiNulls = after?.UsesAnsiNulls,
                    beforeUsesQuotedIdentifier = before?.UsesQuotedIdentifier,
                    afterUsesQuotedIdentifier = after?.UsesQuotedIdentifier,
                    beforeModifyDate = before?.ModifyDate,
                    afterModifyDate = after?.ModifyDate
                };
            }).ToArray();

            var tableTypeResults = plan.TableTypesToSnapshot.Select(target =>
            {
                var key = $"{target.Schema}.{target.Name}";
                beforeTypes.TryGetValue(key, out var before);
                afterTypes.TryGetValue(key, out var after);
                return new
                {
                    schema = target.Schema,
                    name = target.Name,
                    existedBefore = before is not null,
                    existsAfter = after is not null,
                    changed = before?.Sha256 != after?.Sha256,
                    beforeSha256 = before?.Sha256,
                    afterSha256 = after?.Sha256,
                    afterColumnCount = after?.ColumnCount
                };
            }).ToArray();

            var tableResults = plan.TablesToSnapshot.Select(target =>
            {
                var key = $"{target.Schema}.{target.Name}";
                beforeTables.TryGetValue(key, out var before);
                afterTables.TryGetValue(key, out var after);
                return new
                {
                    schema = target.Schema,
                    name = target.Name,
                    existedBefore = before is not null,
                    existsAfter = after is not null,
                    changed = before?.SchemaSha256 != after?.SchemaSha256,
                    beforeSchemaSha256 = before?.SchemaSha256,
                    afterSchemaSha256 = after?.SchemaSha256,
                    beforeColumnCount = before?.ColumnCount,
                    afterColumnCount = after?.ColumnCount,
                    beforeIndexCount = before?.IndexCount,
                    afterIndexCount = after?.IndexCount,
                    afterModifyDate = after?.ModifyDate
                };
            }).ToArray();

            return new
            {
                ok = true,
                dryRun = false,
                transactionCommitted = true,
                database = targetDatabase,
                source = new
                {
                    kind = sourceKind,
                    filePath = resolvedFilePath,
                    encoding = encodingName,
                    scriptSha256
                },
                sessionOptions = new
                {
                    ansiNulls = true,
                    quotedIdentifier = true,
                    explicitAnsiNullsInScript = plan.HasExplicitAnsiNullsOn,
                    explicitQuotedIdentifierInScript = plan.HasExplicitQuotedIdentifierOn
                },
                batchCount = plan.Batches.Length,
                executedBatches,
                modules = moduleResults,
                tableTypes = tableTypeResults,
                tables = tableResults,
                backupFiles,
                deploymentElapsedMs = totalStopwatch.ElapsedMilliseconds,
                summary = $"Committed {plan.Batches.Length} batch(es) to '{targetDatabase}' in {totalStopwatch.ElapsedMilliseconds} ms."
            };
        });
    }

    internal static async Task<object> CommitAndInspectDeploymentAsync(
        DbTransaction transaction, string database, string scriptSha256, string[] backupFiles, Func<Task<object>> inspect)
    {
        await TransactionOutcome.CommitAsync(transaction);
        try
        {
            return await inspect();
        }
        catch (Exception ex)
        {
            // Snapshot reads can fail or be cancelled after the server acknowledged COMMIT.
            return new
            {
                ok = true,
                dryRun = false,
                transactionCommitted = true,
                retryable = false,
                database,
                source = new { scriptSha256 },
                backupFiles,
                warning = "Deployment committed, but post-commit checks failed. Do not retry the deployment. Inspect the target separately.",
                errorDetails = new { stage = "post_commit_check", message = ex.Message }
            };
        }
    }

    private async Task EnsureDatabaseReadWriteAtEngineAsync(
        SqlConnection connection,
        string targetDatabase,
        CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               actual_db = DB_NAME(),
                               updateability = CONVERT(NVARCHAR(60), DATABASEPROPERTYEX(DB_NAME(), N'Updateability'));
                           """;
        await using var cmd = CreateCommand(connection, sql);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new SqlMcpException(
                ErrorCodes.SqlConnectionFailed,
                "Unable to verify target database updateability.",
                hint: SqlConnectionFailure.Stop + "连接已建立，但未能确认目标库可写。请核对目标数据库和可写状态。");
        }

        var actualDb = reader.GetString(0);
        var updateability = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
        VerifyDeploymentTarget(targetDatabase, actualDb, updateability);
    }

    internal static void VerifyDeploymentTarget(string targetDatabase, string actualDb, string updateability)
    {
        // Match the explicit catalog key used for authorization, including on case-sensitive servers.
        if (!actualDb.Equals(targetDatabase, StringComparison.Ordinal))
        {
            throw new SqlMcpException(
                ErrorCodes.DeploymentNotAllowed,
                $"Connected database '{actualDb}' did not match requested target '{targetDatabase}'.");
        }

        if (!string.Equals(updateability, "READ_WRITE", StringComparison.OrdinalIgnoreCase))
        {
            throw new SqlMcpException(
                ErrorCodes.DeploymentNotAllowed,
                $"Database '{actualDb}' is reported as '{updateability}' by SQL Server and cannot accept DDL deployments.");
        }
    }

    private SqlCommand CreateTransactionalCommand(SqlConnection connection, SqlTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandType = CommandType.Text;
        command.CommandTimeout = Math.Max(_options.Limits.CommandTimeoutSeconds, 30);
        return command;
    }

    private async Task<Dictionary<string, ModuleSnapshotData>> ReadModuleSnapshotsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        IReadOnlyList<DdlTargetIdentity> targets,
        CancellationToken cancellationToken)
    {
        var dict = new Dictionary<string, ModuleSnapshotData>(StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0)
        {
            return dict;
        }

        const string sql = """
                           SELECT TOP 1
                               schema_name = s.name,
                               object_name = o.name,
                               object_type = RTRIM(o.type),
                               object_type_desc = o.type_desc,
                               create_date = o.create_date,
                               modify_date = o.modify_date,
                               uses_ansi_nulls = m.uses_ansi_nulls,
                               uses_quoted_identifier = m.uses_quoted_identifier,
                               is_encrypted = CONVERT(INT, OBJECTPROPERTYEX(o.object_id, N'IsEncrypted')),
                               definition = m.definition
                           FROM sys.objects o
                           INNER JOIN sys.schemas s ON s.schema_id = o.schema_id
                           LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id
                           WHERE s.name = @schema
                             AND o.name = @name
                             AND o.type IN (N'P', N'PC', N'FN', N'IF', N'TF', N'V', N'TR');
                           """;

        foreach (var target in targets)
        {
            await using var cmd = CreateTransactionalCommand(connection, transaction, sql);
            cmd.Parameters.Add(new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = target.Schema });
            cmd.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = target.Name });
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                continue;
            }

            var schemaName = reader.GetString(0);
            var objName = reader.GetString(1);
            var objType = reader.GetString(2);
            var objTypeDesc = reader.GetString(3);
            var createDate = reader.GetDateTime(4);
            var modifyDate = reader.GetDateTime(5);
            var usesAnsiNulls = !reader.IsDBNull(6) && reader.GetBoolean(6);
            var usesQuotedIdentifier = !reader.IsDBNull(7) && reader.GetBoolean(7);
            var isEncrypted = !reader.IsDBNull(8) && reader.GetInt32(8) == 1;
            var definition = reader.IsDBNull(9) ? null : reader.GetString(9);

            if (string.IsNullOrWhiteSpace(definition))
            {
                throw new SqlMcpException(
                    ErrorCodes.ModuleDefinitionNotAvailable,
                    $"Refusing to overwrite existing module '{schemaName}.{objName}' because its current definition cannot be read for backup.",
                    isEncrypted ? "Module is encrypted." : "sys.sql_modules.definition returned NULL.",
                    "Verify VIEW DEFINITION permission or inspect the module manually before deploying.");
            }

            dict[$"{schemaName}.{objName}"] = new ModuleSnapshotData(
                schemaName,
                objName,
                objType,
                objTypeDesc,
                createDate,
                modifyDate,
                usesAnsiNulls,
                usesQuotedIdentifier,
                definition,
                ComputeSha256Hex(definition));
        }

        return dict;
    }

    private async Task<Dictionary<string, TableTypeSnapshotData>> ReadTableTypeSnapshotsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        IReadOnlyList<DdlTargetIdentity> targets,
        CancellationToken cancellationToken)
    {
        var dict = new Dictionary<string, TableTypeSnapshotData>(StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0)
        {
            return dict;
        }

        const string columnsSql = """
                                  SELECT
                                      schema_name = s.name,
                                      type_name = tt.name,
                                      type_table_object_id = tt.type_table_object_id,
                                      column_id = c.column_id,
                                      column_name = c.name,
                                      data_type = bt.name,
                                      max_length = c.max_length,
                                      precision = c.precision,
                                      scale = c.scale,
                                      is_nullable = c.is_nullable,
                                      is_identity = c.is_identity,
                                      seed_value = CONVERT(NVARCHAR(50), ic.seed_value),
                                      increment_value = CONVERT(NVARCHAR(50), ic.increment_value),
                                      default_definition = dc.definition,
                                      computed_definition = cc.definition,
                                      is_persisted = ISNULL(cc.is_persisted, 0)
                                  FROM sys.table_types tt
                                  INNER JOIN sys.schemas s ON s.schema_id = tt.schema_id
                                  INNER JOIN sys.columns c ON c.object_id = tt.type_table_object_id
                                  INNER JOIN sys.types bt ON bt.user_type_id = c.system_type_id AND bt.user_type_id = bt.system_type_id
                                  LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
                                  LEFT JOIN sys.default_constraints dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
                                  LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
                                  WHERE s.name = @schema AND tt.name = @name
                                  ORDER BY c.column_id;
                                  """;

        const string keysSql = """
                               SELECT
                                   is_primary_key = i.is_primary_key,
                                   is_unique_constraint = i.is_unique_constraint,
                                   type_desc = i.type_desc,
                                   key_columns = STRING_AGG(
                                       QUOTENAME(c.name) + CASE WHEN ic.is_descending_key = 1 THEN N' DESC' ELSE N' ASC' END,
                                       N', ') WITHIN GROUP (ORDER BY ic.key_ordinal)
                               FROM sys.indexes i
                               INNER JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
                               INNER JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                               WHERE i.object_id = @tableObjId
                                 AND (i.is_primary_key = 1 OR i.is_unique_constraint = 1)
                               GROUP BY i.index_id, i.is_primary_key, i.is_unique_constraint, i.type_desc
                               ORDER BY i.index_id;
                               """;

        foreach (var target in targets)
        {
            var colLines = new List<string>();
            string? schemaName = null;
            string? typeName = null;
            int? typeTableObjectId = null;

            await using (var cmd = CreateTransactionalCommand(connection, transaction, columnsSql))
            {
                cmd.Parameters.Add(new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = target.Schema });
                cmd.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = target.Name });
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    schemaName ??= reader.GetString(0);
                    typeName ??= reader.GetString(1);
                    typeTableObjectId ??= reader.GetInt32(2);
                    var colName = reader.GetString(4);
                    var dataType = reader.GetString(5);
                    var maxLength = reader.GetInt16(6);
                    var precision = reader.GetByte(7);
                    var scale = reader.GetByte(8);
                    var isNullable = reader.GetBoolean(9);
                    var isIdentity = reader.GetBoolean(10);
                    var seed = reader.IsDBNull(11) ? "1" : reader.GetString(11);
                    var increment = reader.IsDBNull(12) ? "1" : reader.GetString(12);
                    var defaultDef = reader.IsDBNull(13) ? null : reader.GetString(13);
                    var computedDef = reader.IsDBNull(14) ? null : reader.GetString(14);
                    var isPersisted = reader.GetBoolean(15);

                    if (!string.IsNullOrWhiteSpace(computedDef))
                    {
                        colLines.Add($"    [{colName}] AS {computedDef}{(isPersisted ? " PERSISTED" : string.Empty)}");
                        continue;
                    }

                    var formattedType = FormatSqlDataType(dataType, maxLength, precision, scale);
                    var sb = new StringBuilder();
                    sb.Append($"    [{colName}] {formattedType}");
                    if (isIdentity)
                    {
                        sb.Append($" IDENTITY({seed},{increment})");
                    }

                    sb.Append(isNullable ? " NULL" : " NOT NULL");
                    if (!string.IsNullOrWhiteSpace(defaultDef))
                    {
                        sb.Append($" DEFAULT {defaultDef}");
                    }

                    colLines.Add(sb.ToString());
                }
            }

            if (typeTableObjectId is null || schemaName is null || typeName is null)
            {
                continue;
            }

            var columnCount = colLines.Count;
            await using (var keyCmd = CreateTransactionalCommand(connection, transaction, keysSql))
            {
                keyCmd.Parameters.Add(new SqlParameter("@tableObjId", SqlDbType.Int) { Value = typeTableObjectId.Value });
                await using var keyReader = await keyCmd.ExecuteReaderAsync(cancellationToken);
                while (await keyReader.ReadAsync(cancellationToken))
                {
                    var isPk = keyReader.GetBoolean(0);
                    var clusterKind = keyReader.GetString(2).Contains("NONCLUSTERED", StringComparison.OrdinalIgnoreCase)
                        ? "NONCLUSTERED"
                        : "CLUSTERED";
                    var keyCols = keyReader.GetString(3);
                    colLines.Add(isPk
                        ? $"    PRIMARY KEY {clusterKind} ({keyCols})"
                        : $"    UNIQUE {clusterKind} ({keyCols})");
                }
            }

            var reconstructedDdl = string.Concat(
                $"CREATE TYPE [{schemaName}].[{typeName}] AS TABLE (\r\n",
                string.Join(",\r\n", colLines),
                "\r\n);");
            dict[$"{schemaName}.{typeName}"] = new TableTypeSnapshotData(
                schemaName,
                typeName,
                columnCount,
                reconstructedDdl,
                ComputeSha256Hex(reconstructedDdl));
        }

        return dict;
    }

    private async Task<Dictionary<string, TableSummarySnapshotData>> ReadTableSummarySnapshotsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        IReadOnlyList<DdlTargetIdentity> targets,
        CancellationToken cancellationToken)
    {
        var dict = new Dictionary<string, TableSummarySnapshotData>(StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0)
        {
            return dict;
        }

        const string sql = """
                           SELECT
                               schema_name = s.name,
                               table_name = t.name,
                               create_date = t.create_date,
                               modify_date = t.modify_date,
                               column_summary = (
                                   SELECT
                                       c.column_id,
                                       c.name,
                                       type_name = bt.name,
                                       c.max_length,
                                       c.precision,
                                       c.scale,
                                       c.is_nullable,
                                       c.is_identity,
                                       default_def = dc.definition
                                   FROM sys.columns c
                                   INNER JOIN sys.types bt ON bt.user_type_id = c.system_type_id AND bt.user_type_id = bt.system_type_id
                                   LEFT JOIN sys.default_constraints dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
                                   WHERE c.object_id = t.object_id
                                   ORDER BY c.column_id
                                   FOR JSON PATH
                               ),
                               index_summary = (
                                   SELECT
                                       i.name,
                                       i.type_desc,
                                       i.is_unique,
                                       i.is_primary_key,
                                       i.filter_definition
                                   FROM sys.indexes i
                                   WHERE i.object_id = t.object_id AND i.is_hypothetical = 0 AND i.type > 0
                                   ORDER BY i.index_id
                                   FOR JSON PATH
                               )
                           FROM sys.tables t
                           INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
                           WHERE s.name = @schema AND t.name = @name;
                           """;

        foreach (var target in targets)
        {
            await using var cmd = CreateTransactionalCommand(connection, transaction, sql);
            cmd.Parameters.Add(new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = target.Schema });
            cmd.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = target.Name });
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                continue;
            }

            var schemaName = reader.GetString(0);
            var tableName = reader.GetString(1);
            var createDate = reader.GetDateTime(2);
            var modifyDate = reader.GetDateTime(3);
            var colJson = reader.IsDBNull(4) ? "[]" : reader.GetString(4);
            var idxJson = reader.IsDBNull(5) ? "[]" : reader.GetString(5);
            using var colDoc = JsonDocument.Parse(colJson);
            using var idxDoc = JsonDocument.Parse(idxJson);
            var colCount = colDoc.RootElement.GetArrayLength();
            var idxCount = idxDoc.RootElement.GetArrayLength();
            var combinedJson = $"{{\"columns\":{colJson},\"indexes\":{idxJson}}}";

            dict[$"{schemaName}.{tableName}"] = new TableSummarySnapshotData(
                schemaName,
                tableName,
                createDate,
                modifyDate,
                colCount,
                idxCount,
                combinedJson,
                ComputeSha256Hex(combinedJson));
        }

        return dict;
    }

    private async Task<string[]> WritePreDeploymentBackupsAsync(
        string targetDatabase,
        string? sourceFilePath,
        string encodingName,
        string scriptSha256,
        IReadOnlyDictionary<string, ModuleSnapshotData> beforeModules,
        IReadOnlyDictionary<string, TableTypeSnapshotData> beforeTypes,
        IReadOnlyDictionary<string, TableSummarySnapshotData> beforeTables,
        CancellationToken cancellationToken)
    {
        if (beforeModules.Count == 0 && beforeTypes.Count == 0 && beforeTables.Count == 0)
        {
            return [];
        }

        var now = DateTimeOffset.Now;
        var dayFolder = Path.Combine(
            _options.Deployment.ResolvedBackupDirectory,
            SanitizeFileSegment(targetDatabase),
            now.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dayFolder);

        var prefix = $"{now.ToString("yyyyMMdd_HHmmss_fff", System.Globalization.CultureInfo.InvariantCulture)}_{Guid.NewGuid().ToString("N")[..6]}";
        var writtenFiles = new List<string>();

        foreach (var module in beforeModules.Values)
        {
            var fileName = $"{prefix}_{SanitizeFileSegment(module.Schema)}.{SanitizeFileSegment(module.Name)}.before.sql";
            var fullPath = Path.Combine(dayFolder, fileName);
            var ansiNullsLiteral = module.UsesAnsiNulls ? "ON" : "OFF";
            var quotedIdLiteral = module.UsesQuotedIdentifier ? "ON" : "OFF";
            var dropKeyword = module.ObjectType switch
            {
                "P" or "PC" => "PROCEDURE",
                "FN" or "IF" or "TF" => "FUNCTION",
                "V" => "VIEW",
                "TR" => "TRIGGER",
                _ => "PROCEDURE"
            };
            var content = string.Concat(
                $"-- sqlserver-mcp pre-deployment module backup\r\n",
                $"-- CapturedAt: {now:O}\r\n",
                $"-- Database: {targetDatabase} | Object: [{module.Schema}].[{module.Name}] ({module.ObjectTypeDesc})\r\n",
                $"-- OriginalModifyDate: {module.ModifyDate:O} | OriginalSha256: {module.Sha256}\r\n",
                $"SET ANSI_NULLS {ansiNullsLiteral};\r\nGO\r\n",
                $"SET QUOTED_IDENTIFIER {quotedIdLiteral};\r\nGO\r\n",
                $"DROP {dropKeyword} IF EXISTS [{module.Schema}].[{module.Name}];\r\nGO\r\n",
                module.Definition.TrimEnd(),
                "\r\nGO\r\n");
            await File.WriteAllTextAsync(fullPath, content, Utf8WithBom, cancellationToken);
            writtenFiles.Add(fullPath);
        }

        foreach (var tableType in beforeTypes.Values)
        {
            var fileName = $"{prefix}_type_{SanitizeFileSegment(tableType.Schema)}.{SanitizeFileSegment(tableType.Name)}.before.sql";
            var fullPath = Path.Combine(dayFolder, fileName);
            var content = string.Concat(
                $"-- sqlserver-mcp pre-deployment user-defined table type backup\r\n",
                $"-- CapturedAt: {now:O}\r\n",
                $"-- Database: {targetDatabase} | Type: [{tableType.Schema}].[{tableType.Name}] | Sha256: {tableType.Sha256}\r\n",
                $"IF TYPE_ID(N'[{tableType.Schema}].[{tableType.Name}]') IS NOT NULL\r\n    DROP TYPE [{tableType.Schema}].[{tableType.Name}];\r\nGO\r\n",
                tableType.ReconstructedDdl,
                "\r\nGO\r\n");
            await File.WriteAllTextAsync(fullPath, content, Utf8WithBom, cancellationToken);
            writtenFiles.Add(fullPath);
        }

        var manifestPath = Path.Combine(dayFolder, $"{prefix}_manifest.before.json");
        var manifestPayload = JsonSerializer.Serialize(
            new
            {
                capturedAt = now,
                server = _options.Server,
                database = targetDatabase,
                sourceFilePath,
                sourceEncoding = encodingName,
                scriptSha256,
                modules = beforeModules.Values.Select(FormatModuleSnapshotSummary).ToArray(),
                tableTypes = beforeTypes.Values.Select(FormatTableTypeSnapshotSummary).ToArray(),
                tables = beforeTables.Values.Select(t => new
                {
                    t.Schema,
                    t.Name,
                    t.CreateDate,
                    t.ModifyDate,
                    t.ColumnCount,
                    t.IndexCount,
                    t.SchemaSha256,
                    schemaMetadata = JsonSerializer.Deserialize<JsonElement>(t.RawMetadataJson)
                }).ToArray()
            },
            JsonResponse.Options);
        await File.WriteAllTextAsync(manifestPath, manifestPayload, Utf8WithBom, cancellationToken);
        writtenFiles.Add(manifestPath);

        return writtenFiles.ToArray();
    }

    private static object FormatModuleSnapshotSummary(ModuleSnapshotData m) => new
    {
        m.Schema,
        m.Name,
        m.ObjectType,
        m.ObjectTypeDesc,
        m.CreateDate,
        m.ModifyDate,
        m.UsesAnsiNulls,
        m.UsesQuotedIdentifier,
        m.Sha256
    };

    private static object FormatTableTypeSnapshotSummary(TableTypeSnapshotData t) => new
    {
        t.Schema,
        t.Name,
        t.ColumnCount,
        t.Sha256
    };

    private static object FormatTableSnapshotSummary(TableSummarySnapshotData t) => new
    {
        t.Schema,
        t.Name,
        t.CreateDate,
        t.ModifyDate,
        t.ColumnCount,
        t.IndexCount,
        t.SchemaSha256
    };

    private static string FormatSqlDataType(string dataType, short maxLength, byte precision, byte scale)
    {
        var upper = dataType.ToUpperInvariant();
        return upper switch
        {
            "NVARCHAR" or "NCHAR" => maxLength == -1 ? $"{upper}(MAX)" : $"{upper}({maxLength / 2})",
            "VARCHAR" or "CHAR" or "VARBINARY" or "BINARY" => maxLength == -1 ? $"{upper}(MAX)" : $"{upper}({maxLength})",
            "DECIMAL" or "NUMERIC" => $"{upper}({precision},{scale})",
            "DATETIME2" or "TIME" or "DATETIMEOFFSET" => $"{upper}({scale})",
            _ => upper
        };
    }

    private static string SanitizeFileSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        return new string(chars);
    }

    private sealed record ModuleSnapshotData(
        string Schema,
        string Name,
        string ObjectType,
        string ObjectTypeDesc,
        DateTime CreateDate,
        DateTime ModifyDate,
        bool UsesAnsiNulls,
        bool UsesQuotedIdentifier,
        string Definition,
        string Sha256);

    private sealed record TableTypeSnapshotData(
        string Schema,
        string Name,
        int ColumnCount,
        string ReconstructedDdl,
        string Sha256);

    private sealed record TableSummarySnapshotData(
        string Schema,
        string Name,
        DateTime CreateDate,
        DateTime ModifyDate,
        int ColumnCount,
        int IndexCount,
        string RawMetadataJson,
        string SchemaSha256);
}
