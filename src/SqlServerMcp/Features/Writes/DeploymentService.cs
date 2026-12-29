using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Features.Writes;

internal sealed class DeploymentService(
    SqlServerMcpOptions options,
    IWriteConnections connections,
    DdlDeploymentSqlGuard guard,
    Action<string> clearDatabaseMetadataCaches)
{
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);
    private readonly DeploymentSnapshotReader _snapshots =
        new(options.Limits.CommandTimeoutSeconds, SqlMetadataService.ComputeSha256Hex);

    public async Task<object> DeployTsqlScriptAsync(
        string database,
        string? filePath,
        string? script,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var targetDatabase = options.ResolveWritableDatabase(database);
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
            var decoded = await SqlFileTextDecoder.ReadSqlFileAsync(
                filePath!, cancellationToken, SqlMetadataService.MaxCompareFileBytes);
            scriptText = decoded.Text;
            resolvedFilePath = decoded.FullPath;
            encodingName = decoded.EncodingName;
            sourceKind = "file";
        }
        else
        {
            scriptText = script!;
            if (Encoding.UTF8.GetByteCount(scriptText) > SqlMetadataService.MaxCompareFileBytes)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "Inline T-SQL script exceeds maximum allowed size.",
                    $"Maximum size is {SqlMetadataService.MaxCompareFileBytes} bytes.");
            }

            encodingName = "inline-utf16";
            sourceKind = "inline";
        }

        var scriptSha256 = SqlMetadataService.ComputeSha256Hex(scriptText);
        var plan = guard.ValidateAndBuildPlan(scriptText);

        var source = new
        {
            kind = sourceKind,
            filePath = resolvedFilePath,
            encoding = encodingName,
            scriptSha256
        };
        var sessionOptions = new
        {
            ansiNulls = true,
            quotedIdentifier = true,
            explicitAnsiNullsInScript = plan.HasExplicitAnsiNullsOn,
            explicitQuotedIdentifierInScript = plan.HasExplicitQuotedIdentifierOn
        };

        if (dryRun)
        {
            await using var readOnlyConn = await connections.OpenInspectionAsync(targetDatabase, cancellationToken);
            var dryBefore = await ReadSnapshotsAsync(readOnlyConn, transaction: null, plan, cancellationToken);

            return new
            {
                ok = true,
                dryRun = true,
                transactionCommitted = false,
                database = targetDatabase,
                source,
                sessionOptions,
                batchCount = plan.Batches.Length,
                batches = plan.Batches.Select(b => new
                {
                    b.BatchIndex,
                    b.StartLine,
                    b.StatementKinds,
                    targets = b.TouchedTargets.Select(t => new { kind = t.Kind.ToString(), t.Schema, t.Name, t.ParentName }).ToArray()
                }).ToArray(),
                existingModules = dryBefore.Modules.Values.Select(FormatModuleSnapshotSummary).ToArray(),
                existingTableTypes = dryBefore.Types.Values.Select(FormatTableTypeSnapshotSummary).ToArray(),
                existingTables = dryBefore.Tables.Values.Select(FormatTableSnapshotSummary).ToArray(),
                backupFiles = Array.Empty<string>(),
                summary = $"Dry-run AST guard and target inspection passed for {plan.Batches.Length} batch(es) on '{targetDatabase}'."
            };
        }

        await using var connection = await connections.OpenDeploymentAsync(targetDatabase, cancellationToken);
        var target = await _snapshots.ReadTargetAsync(connection, cancellationToken);
        VerifyDeploymentTarget(targetDatabase, target.Database, target.Updateability);

        var timeout = options.Limits.CommandTimeoutSeconds;
        var totalStopwatch = Stopwatch.StartNew();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        Snapshots originals;
        string[] backupFiles = [];
        var executedBatches = new List<object>(plan.Batches.Length);
        DdlBatchPlan? activeBatch = null;
        try
        {
            var setup = $"SET LOCK_TIMEOUT {options.Limits.LockTimeoutMs}; SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON;";
            await using var state = WriteCommands.CreateDeployment(
                connection, transaction, setup + TransactionOutcome.ReadIdSql, timeout);
            if (await state.ExecuteScalarAsync(cancellationToken) is not long transactionId)
                throw new SqlMcpException(ErrorCodes.DeploymentGuardRejected, "A committable local transaction is required.");

            originals = await ReadSnapshotsAsync(connection, transaction, plan, cancellationToken);

            backupFiles = await WritePreDeploymentBackupsAsync(
                targetDatabase,
                resolvedFilePath,
                encodingName,
                scriptSha256,
                originals,
                cancellationToken);

            foreach (var batch in plan.Batches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batchWatch = Stopwatch.StartNew();
                activeBatch = batch;
                await using var batchCmd = WriteCommands.CreateDeployment(connection, transaction, batch.SqlText, timeout);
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
        catch (Exception ex) when (activeBatch is not null &&
            WriteCommands.TryGetSqlError(ex, out var number, out var line))
        {
            var failure = await TransactionOutcome.TryRollbackAsync(transaction);
            var fileLine = line > 0 ? activeBatch.StartLine + line - 1 : activeBatch.StartLine;
            var batchError = new SqlMcpException(
                TransactionOutcome.Classify(ex),
                $"Batch {activeBatch.BatchIndex}/{plan.Batches.Length} failed: {ex.Message}",
                $"SQL Error {number} at file line {fileLine} (batch {activeBatch.BatchIndex} line {line}): {ex.Message}",
                failure is null ? "The deployment transaction was rolled back. Review the reported SQL error." : null,
                ex,
                number,
                fileLine,
                errorDetails: new
                {
                    stage = "batch_execution",
                    failedBatchIndex = activeBatch.BatchIndex,
                    totalBatches = plan.Batches.Length,
                    batchStartLine = activeBatch.StartLine,
                    batchLineNumber = line,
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
            clearDatabaseMetadataCaches(targetDatabase);
            var updated = await ReadSnapshotsAsync(connection, transaction: null, plan, cancellationToken);

            var moduleResults = plan.ModulesToSnapshot.Select(target =>
            {
                var key = $"{target.Schema}.{target.Name}";
                originals.Modules.TryGetValue(key, out var before);
                updated.Modules.TryGetValue(key, out var after);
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
                originals.Types.TryGetValue(key, out var before);
                updated.Types.TryGetValue(key, out var after);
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
                originals.Tables.TryGetValue(key, out var before);
                updated.Tables.TryGetValue(key, out var after);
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
                source,
                sessionOptions,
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

    private sealed record Snapshots(
        IReadOnlyDictionary<string, ModuleSnapshotData> Modules,
        IReadOnlyDictionary<string, TableTypeSnapshotData> Types,
        IReadOnlyDictionary<string, TableSummarySnapshotData> Tables);

    private async Task<Snapshots> ReadSnapshotsAsync(
        DbConnection connection, DbTransaction? transaction, DdlDeploymentPlan plan, CancellationToken token)
    {
        // Keep all three reads sequential on the same connection, with the transaction only before DDL.
        return new Snapshots(
            await _snapshots.ReadModuleSnapshotsAsync(connection, transaction, Names(plan.ModulesToSnapshot), token),
            await _snapshots.ReadTableTypeSnapshotsAsync(connection, transaction, Names(plan.TableTypesToSnapshot), token),
            await _snapshots.ReadTableSummarySnapshotsAsync(connection, transaction, Names(plan.TablesToSnapshot), token));

        static IEnumerable<(string Schema, string Name)> Names(DdlTargetIdentity[] targets) =>
            targets.Select(target => (target.Schema, target.Name));
    }

    private async Task<string[]> WritePreDeploymentBackupsAsync(
        string targetDatabase,
        string? sourceFilePath,
        string encodingName,
        string scriptSha256,
        Snapshots before,
        CancellationToken cancellationToken)
    {
        if (before.Modules.Count == 0 && before.Types.Count == 0 && before.Tables.Count == 0)
        {
            return [];
        }

        var now = DateTimeOffset.Now;
        var dayFolder = Path.Combine(
            options.Deployment.ResolvedBackupDirectory,
            SanitizeFileSegment(targetDatabase),
            now.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dayFolder);

        var prefix = $"{now.ToString("yyyyMMdd_HHmmss_fff", System.Globalization.CultureInfo.InvariantCulture)}_{Guid.NewGuid().ToString("N")[..6]}";
        var writtenFiles = new List<string>();

        foreach (var module in before.Modules.Values)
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

        foreach (var tableType in before.Types.Values)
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
                server = options.Server,
                database = targetDatabase,
                sourceFilePath,
                sourceEncoding = encodingName,
                scriptSha256,
                modules = before.Modules.Values.Select(FormatModuleSnapshotSummary).ToArray(),
                tableTypes = before.Types.Values.Select(FormatTableTypeSnapshotSummary).ToArray(),
                tables = before.Tables.Values.Select(t => new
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

    private static string SanitizeFileSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        return new string(chars);
    }
}
