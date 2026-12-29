using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.DataAccess;

internal sealed class DeploymentSnapshotReader(int timeoutSeconds, Func<string, string> hash)
{
    internal async Task<(string Database, string Updateability)> ReadTargetAsync(
        DbConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               actual_db = DB_NAME(),
                               updateability = CONVERT(NVARCHAR(60), DATABASEPROPERTYEX(DB_NAME(), N'Updateability'));
                           """;
        await using var cmd = WriteCommands.Create(connection, null, sql, timeoutSeconds);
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
        return (actualDb, updateability);
    }

    internal async Task<Dictionary<string, ModuleSnapshotData>> ReadModuleSnapshotsAsync(
        DbConnection connection,
        DbTransaction? transaction,
        IEnumerable<(string Schema, string Name)> targets,
        CancellationToken cancellationToken)
    {
        var dict = new Dictionary<string, ModuleSnapshotData>(StringComparer.OrdinalIgnoreCase);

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
            await using var cmd = WriteCommands.CreateDeployment(connection, transaction, sql, timeoutSeconds);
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
                hash(definition));
        }

        return dict;
    }

    internal async Task<Dictionary<string, TableTypeSnapshotData>> ReadTableTypeSnapshotsAsync(
        DbConnection connection,
        DbTransaction? transaction,
        IEnumerable<(string Schema, string Name)> targets,
        CancellationToken cancellationToken)
    {
        var dict = new Dictionary<string, TableTypeSnapshotData>(StringComparer.OrdinalIgnoreCase);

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

            await using (var cmd = WriteCommands.CreateDeployment(connection, transaction, columnsSql, timeoutSeconds))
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
            await using (var keyCmd = WriteCommands.CreateDeployment(connection, transaction, keysSql, timeoutSeconds))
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
                hash(reconstructedDdl));
        }

        return dict;
    }

    internal async Task<Dictionary<string, TableSummarySnapshotData>> ReadTableSummarySnapshotsAsync(
        DbConnection connection,
        DbTransaction? transaction,
        IEnumerable<(string Schema, string Name)> targets,
        CancellationToken cancellationToken)
    {
        var dict = new Dictionary<string, TableSummarySnapshotData>(StringComparer.OrdinalIgnoreCase);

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
            await using var cmd = WriteCommands.CreateDeployment(connection, transaction, sql, timeoutSeconds);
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
                hash(combinedJson));
        }

        return dict;
    }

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
}

internal sealed record ModuleSnapshotData(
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

internal sealed record TableTypeSnapshotData(
    string Schema,
    string Name,
    int ColumnCount,
    string ReconstructedDdl,
    string Sha256);

internal sealed record TableSummarySnapshotData(
    string Schema,
    string Name,
    DateTime CreateDate,
    DateTime ModifyDate,
    int ColumnCount,
    int IndexCount,
    string RawMetadataJson,
    string SchemaSha256);
