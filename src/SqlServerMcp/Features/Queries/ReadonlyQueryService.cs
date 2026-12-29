using SqlServerMcp.DataAccess;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Core.Reports;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using static SqlServerMcp.Core.SqlText;
using static SqlServerMcp.Sql.QueryResults;
using static SqlServerMcp.Sql.ShowplanSummaryBuilder;
using static SqlServerMcp.Sql.SqlParameters;
using static SqlServerMcp.Sql.TableDescription;

namespace SqlServerMcp.Features.Queries;

internal sealed class ReadonlyQueryService(SqlMetadataService source, IReadonlyQueryReader database)
{
    private LimitOptions Limits => source.QueryOptions.Limits;

    public Task<object> ExplainQueryPlanAsync(
        string? sql = null,
        bool includeXml = false,
        CancellationToken cancellationToken = default,
        string? sqlFile = null,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
        => ExplainQueryPlanCoreAsync(new SqlInput(sql, sqlFile), includeXml, cancellationToken, timeoutSeconds, templateValues, sessionContext);

    internal async Task<object> ExplainQueryPlanCoreAsync(
        SqlInput input,
        bool includeXml,
        CancellationToken cancellationToken,
        int? timeoutSeconds,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        var commandTimeout = source.ResolveCommandTimeoutSeconds(timeoutSeconds);
        var (sql, sourceFile) = await input.ResolveAsync(cancellationToken, templateValues);
        var context = ValidateSessionContext(sessionContext);
        source.QueryGuard.ValidateShowplanQuery(sql, source.QueryDatabase);

        var stopwatch = Stopwatch.StartNew();
        var request = new ReadonlyQueryCommand(QueryReadMode.Showplan, sql, [], commandTimeout, context);
        return await database.ReadAsync(request, ReadPlanAsync, cancellationToken);

        async Task<object> ReadPlanAsync(DbDataReader reader)
        {
            var plans = new List<string>();
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!reader.IsDBNull(0))
                {
                    var plan = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty;
                    plans.Add(sourceFile is null ? plan : RemoveShowplanStatementText(plan));
                }
            }

            stopwatch.Stop();
            return input.WithAdvice(new
            {
                sourceFile,
                statementCount = plans.Count,
                summary = SummarizeShowplanXml(plans),
                xmlIncluded = includeXml,
                showplanXml = includeXml ? plans : null,
                elapsedMs = stopwatch.ElapsedMilliseconds
            });
        }
    }

    public Task<object> ExplainQueryPlanSummaryAsync(
        string? sql = null,
        CancellationToken cancellationToken = default,
        string? sqlFile = null,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
        => ExplainQueryPlanAsync(sql, false, cancellationToken, sqlFile, timeoutSeconds, templateValues, sessionContext);

    public Task<object> DescribeQueryResultAsync(
        string? sql = null,
        IReadOnlyDictionary<string, object?>? parameters = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        CancellationToken cancellationToken = default,
        string? sqlFile = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
        => DescribeQueryResultCoreAsync(new SqlInput(sql, sqlFile), parameters, templateValues, cancellationToken, sessionContext);

    internal async Task<object> DescribeQueryResultCoreAsync(
        SqlInput input,
        IReadOnlyDictionary<string, object?>? parameters,
        IReadOnlyDictionary<string, object?>? templateValues,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        var (sql, sourceFile) = await input.ResolveAsync(cancellationToken, templateValues);
        var context = ValidateSessionContext(sessionContext);
        source.QueryGuard.ValidateReadonlyQuery(sql, source.QueryDatabase);

        var parameterSpecs = BuildUserSqlParameters(parameters);
        const string metadataSql = """
                                   SELECT
                                       column_ordinal,
                                       name,
                                       is_nullable,
                                       system_type_name,
                                       system_type_id,
                                       max_length,
                                       precision,
                                       scale,
                                       collation_name,
                                       error_number,
                                       error_severity,
                                       error_state,
                                       error_message
                                   FROM sys.dm_exec_describe_first_result_set(@tsql, @params, 0)
                                   ORDER BY CASE WHEN column_ordinal IS NULL THEN 2147483647 ELSE column_ordinal END;
                                   """;

        var rows = await database.ReadRowsAsync(
            metadataSql,
            [
                new("@tsql", SqlDbType.NVarChar, sql, -1),
                new("@params", SqlDbType.NVarChar, parameterSpecs.Count == 0
                    ? DBNull.Value : BuildParameterDefinitionList(parameterSpecs), -1)
            ],
            reader => new QueryResultColumnMetadata(
                reader.GetNullableInt32("column_ordinal"),
                reader.GetNullableString("name"),
                reader.GetNullableInt32("is_nullable"),
                reader.GetNullableString("system_type_name"),
                reader.GetNullableInt32("system_type_id"),
                reader.GetNullableInt32("max_length"),
                reader.GetNullableInt32("precision"),
                reader.GetNullableInt32("scale"),
                reader.GetNullableString("collation_name"),
                reader.GetNullableInt32("error_number"),
                reader.GetNullableInt32("error_severity"),
                reader.GetNullableInt32("error_state"),
                reader.GetNullableString("error_message")),
            cancellationToken, sessionContext: context);

        var error = rows.FirstOrDefault(row => row.ErrorNumber is not null);

        var result = new
        {
            ok = error is null,
            sourceFile,
            parameters = parameterSpecs.Select(ToParameterSummary).ToArray(),
            template = input.Replacements.Length == 0
                ? null
                : new
                {
                    applied = input.Replacements.Any(replacement => replacement.Applied),
                    replacements = input.Replacements.Select(replacement => new
                    {
                        replacement.Placeholder,
                        replacement.Applied,
                        replacement.Occurrences,
                        replacement.ValueLength
                    }).ToArray()
                },
            columns = rows
                .Where(row => row.ColumnOrdinal is not null)
                .Select(row => new
                {
                    ordinal = row.ColumnOrdinal,
                    row.Name,
                    nullable = row.IsNullable == 1,
                    systemTypeName = row.SystemTypeName,
                    row.SystemTypeId,
                    maxLengthBytes = row.MaxLength,
                    maxLengthCharacters = NormalizeResultMaxLengthCharacters(row.MaxLength, row.SystemTypeName),
                    row.Precision,
                    row.Scale,
                    row.CollationName
                })
                .ToArray(),
            columnCount = rows.Count(row => row.ColumnOrdinal is not null),
            error = error is null
                ? null
                : new
                {
                    errorNumber = error.ErrorNumber,
                    errorSeverity = error.ErrorSeverity,
                    errorState = error.ErrorState,
                    errorMessage = error.ErrorMessage
                }
        };
        return error is null ? input.WithAdvice(result) : result;
    }

    public Task<object> RunReadonlyQueryAsync(
        string? sql = null,
        IReadOnlyDictionary<string, object?>? parameters = null,
        int? maxRows = null,
        string? cursor = null,
        CancellationToken cancellationToken = default,
        string? sqlFile = null,
        int? timeoutSeconds = null,
        bool includeColumnTypes = false,
        string? rowFormat = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
        => RunReadonlyQueryCoreAsync(new SqlInput(sql, sqlFile), parameters, maxRows, cursor, cancellationToken, timeoutSeconds, includeColumnTypes, rowFormat, templateValues, sessionContext);

    internal async Task<object> RunReadonlyQueryCoreAsync(
        SqlInput input,
        IReadOnlyDictionary<string, object?>? parameters,
        int? maxRows,
        string? cursor,
        CancellationToken cancellationToken,
        int? timeoutSeconds,
        bool includeColumnTypes,
        string? rowFormat,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        var commandTimeout = source.ResolveCommandTimeoutSeconds(timeoutSeconds);
        rowFormat = NormalizeRowFormat(rowFormat);
        var (sql, sourceFile) = await input.ResolveAsync(cancellationToken, templateValues);
        var context = ValidateSessionContext(sessionContext);
        source.QueryGuard.ValidateReadonlyQuery(sql, source.QueryDatabase);

        var parameterSpecs = BuildUserSqlParameters(parameters);
        var effectiveMaxRows = Limits.ClampRows(maxRows);
        var fingerprintText = $"run_readonly_query\n{sql}\n{JsonSerializer.Serialize(parameters, JsonResponse.Options)}";
        if (context is not null)
        {
            fingerprintText += $"\n{JsonSerializer.Serialize(context.OrderBy(pair => pair.Key, StringComparer.Ordinal))}";
        }

        var fingerprint = ComputeSha256Hex(fingerprintText);
        var offset = source.DecodeCursor(cursor, fingerprint);
        var stopwatch = Stopwatch.StartNew();

        var request = new ReadonlyQueryCommand(QueryReadMode.Query,
            $"SET LOCK_TIMEOUT {Limits.LockTimeoutMs};\n{sql}", parameterSpecs, commandTimeout, context);
        return await database.ReadAsync(request, ReadPageAsync, cancellationToken);

        async Task<object> ReadPageAsync(DbDataReader reader)
        {
            var (columns, rows, rowLimitTruncated, textValuesTruncated, columnsWithTruncatedText, estimatedBytes) =
                await source.ReadResultSetAsync(reader, effectiveMaxRows, offset, includeColumnTypes, rowFormat, 0, cancellationToken);

            stopwatch.Stop();
            var queryTruncated = rowLimitTruncated || textValuesTruncated > 0;
            var truncationReasons = new List<string>();
            if (rowLimitTruncated)
            {
                truncationReasons.Add("maxRows");
            }

            if (textValuesTruncated > 0)
            {
                truncationReasons.Add("maxTextLength");
            }

            var hint = rowLimitTruncated
                ? "Add WHERE filters, select fewer rows, or raise maxRows within the configured server cap."
                : textValuesTruncated > 0
                    ? "Use read_lob with a one-row/one-column SELECT for complete text, resumable chunks, or full-value searchTerms."
                    : null;

            var nextCursor = rowLimitTruncated
                ? source.EncodeCursor(offset + rows.Count, fingerprint)
                : null;

            var result = BuildReadonlyQueryResult(
                columns,
                rows,
                queryTruncated,
                cursor,
                nextCursor,
                rowLimitTruncated,
                textValuesTruncated,
                columnsWithTruncatedText,
                effectiveMaxRows,
                Limits.MaxTextLength,
                Limits.MaxResultMb,
                estimatedBytes,
                truncationReasons.Count == 0 ? null : string.Join(",", truncationReasons),
                hint,
                input.InlineSql ?? sql,
                parameters,
                parameterSpecs.Select(ToParameterSummary).ToArray(),
                stopwatch.ElapsedMilliseconds,
                sourceFile, rowFormat, includeColumnTypes, timeoutSeconds, templateValues, sessionContext,
                source.QueryOptions.ConnectionName, source.QueryDatabase);
            result = input.WithAdvice(result);
            source.EnsureQueryResultBudget(result);
            return result;
        }
    }

    public Task<object> RunReadonlyBatchAsync(
        string? sql = null,
        IReadOnlyDictionary<string, object?>? parameters = null,
        int? maxRows = null,
        CancellationToken cancellationToken = default,
        string? sqlFile = null,
        int? timeoutSeconds = null,
        bool includeColumnTypes = false,
        string? rowFormat = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
        => RunReadonlyBatchCoreAsync(new SqlInput(sql, sqlFile), parameters, maxRows, cancellationToken, timeoutSeconds, includeColumnTypes, rowFormat, templateValues, sessionContext);

    internal async Task<object> RunReadonlyBatchCoreAsync(
        SqlInput input,
        IReadOnlyDictionary<string, object?>? parameters,
        int? maxRows,
        CancellationToken cancellationToken,
        int? timeoutSeconds,
        bool includeColumnTypes,
        string? rowFormat,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        var commandTimeout = source.ResolveCommandTimeoutSeconds(timeoutSeconds);
        rowFormat = NormalizeRowFormat(rowFormat);
        var (sql, sourceFile) = await input.ResolveAsync(cancellationToken, templateValues);
        var context = ValidateSessionContext(sessionContext);
        source.QueryGuard.ValidateReadonlyBatch(sql, source.QueryDatabase);
        var parameterSpecs = BuildUserSqlParameters(parameters);
        var effectiveMaxRows = Limits.ClampRows(maxRows);
        var stopwatch = Stopwatch.StartNew();
        object[] lastColumns = [];
        List<object> lastRows = [];
        var rowLimitTruncated = false;
        var totalTextValuesTruncated = 0;
        var columnsWithTruncatedText = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long estimatedBytes = 0;
        var resultSetCount = 0;
        var totalRowCount = 0;

        var request = new ReadonlyQueryCommand(QueryReadMode.Batch,
            $"SET NOCOUNT ON; SET LOCK_TIMEOUT {Limits.LockTimeoutMs};\n{sql}", parameterSpecs, commandTimeout, context);
        // The reader and rollback must both finish before reporting transactionRolledBack.
        var resultSets = await database.ReadAsync(request, ReadBatchAsync, cancellationToken);

        async Task<List<object>> ReadBatchAsync(DbDataReader reader)
        {
            var sets = new List<object>();
            do
            {
                if (reader.FieldCount <= 0)
                {
                    while (await reader.ReadAsync(cancellationToken))
                    {
                    }

                    continue;
                }

                resultSetCount++;
                var set = await source.ReadResultSetAsync(
                    reader, effectiveMaxRows, 0, includeColumnTypes, rowFormat, estimatedBytes, cancellationToken);
                estimatedBytes = set.EstimatedBytes;
                totalRowCount += set.Rows.Count;
                rowLimitTruncated |= set.RowLimitTruncated;
                totalTextValuesTruncated += set.TextValuesTruncated;
                columnsWithTruncatedText.UnionWith(set.ColumnsWithTruncatedText);
                lastColumns = set.Columns;
                lastRows = set.Rows;
                sets.Add(set.ToBatchResultSet(resultSetCount - 1, effectiveMaxRows, Limits.MaxTextLength));
            }
            while (await reader.NextResultAsync(cancellationToken));
            return sets;
        }

        stopwatch.Stop();
        var truncationReasons = new List<string>();
        if (rowLimitTruncated)
        {
            truncationReasons.Add("maxRows");
        }

        if (totalTextValuesTruncated > 0)
        {
            truncationReasons.Add("maxTextLength");
        }

        var result = BuildReadonlyBatchResult(
            lastColumns,
            lastRows,
            resultSets,
            resultSetCount,
            totalRowCount,
            rowLimitTruncated,
            totalTextValuesTruncated,
            columnsWithTruncatedText.OrderBy(column => column).ToArray(),
            effectiveMaxRows,
            Limits.MaxRows,
            Limits.MaxTextLength,
            Limits.MaxResultMb,
            estimatedBytes,
            truncationReasons.Count == 0 ? null : string.Join(",", truncationReasons),
            parameterSpecs.Select(ToParameterSummary).ToArray(),
            stopwatch.ElapsedMilliseconds,
            sourceFile, rowFormat, source.QueryOptions.ConnectionName, source.QueryDatabase);
        result = input.WithAdvice(result);
        source.EnsureQueryResultBudget(result);
        return result;
    }

    public async Task<object> ReadLobAsync(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters,
        int? chunkSize,
        string? cursor,
        bool inspectBase64GzipXml,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue,
        string[]? searchTerms,
        int? searchContextCharacters,
        int? maxMatchesPerTerm,
        CancellationToken cancellationToken,
        long? offset = null)
    {
        if (offset is < 0)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "read_lob offset must be greater than or equal to 0.",
                $"offset={offset}",
                "Pass a non-negative 0-based character or byte offset.");
        }

        if (offset.HasValue && !string.IsNullOrWhiteSpace(cursor))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Specify either offset or cursor for read_lob, not both.",
                null,
                "Use offset for an initial random-access jump, then pass nextCursor on subsequent pages without offset.");
        }

        source.QueryGuard.ValidateReadonlyQuery(sql, source.QueryDatabase);
        var normalizedSearchTerms = LobValueCodec.NormalizeSearchTerms(searchTerms);
        var parameterSpecs = BuildUserSqlParameters(parameters);
        var responseSafeChunkLimit = Math.Max(
            1,
            Math.Min(
                Limits.MaxLobChunkSize,
                Limits.MaxResultMb * 1024 * 1024 / 12));
        var effectiveChunkSize = chunkSize is null or <= 0
            ? Math.Min(65_536, responseSafeChunkLimit)
            : Math.Clamp(chunkSize.Value, 1, responseSafeChunkLimit);
        var fingerprint = LobValueCodec.ComputeSha256Hex(
            Encoding.UTF8.GetBytes(
                $"read_lob\n{source.CursorDatabase}\n{sql}\n{JsonSerializer.Serialize(parameters, JsonResponse.Options)}"));
        var cursorState = LobValueCodec.DecodeCursor(cursor, fingerprint);
        var effectiveOffset = cursorState?.Offset ?? offset ?? 0;
        var maxLobBytes = Limits.MaxLobMb * 1024L * 1024L;
        var stopwatch = Stopwatch.StartNew();

        var request = new ReadonlyQueryCommand(QueryReadMode.Lob,
            $"SET LOCK_TIMEOUT {Limits.LockTimeoutMs};\n{sql}", parameterSpecs, Limits.CommandTimeoutSeconds);
        return await database.ReadAsync(request, ReadValueAsync, cancellationToken);

        async Task<object> ReadValueAsync(DbDataReader reader)
        {
            if (reader.FieldCount != 1)
            {
                throw new SqlMcpException(
                    ErrorCodes.LobShapeInvalid,
                    "read_lob requires exactly one selected column.",
                    $"fieldCount={reader.FieldCount}",
                    "Submit one guarded SELECT that returns one LOB column from one row.",
                    errorDetails: new { expectedColumns = 1, actualColumns = reader.FieldCount });
            }

            if (!await reader.ReadAsync(cancellationToken))
            {
                if (cursorState is not null)
                {
                    throw LobValueCodec.CreateExpiredCursorForMissingValue(cursorState, "row_missing");
                }

                throw new SqlMcpException(
                    ErrorCodes.LobShapeInvalid,
                    "read_lob query returned no rows.",
                    null,
                    "Check the key predicate and target environment.",
                    errorDetails: new { expectedRows = 1, actualRows = 0 });
            }

            var columnName = reader.GetName(0);
            var sqlType = reader.GetDataTypeName(0);
            if (reader.IsDBNull(0))
            {
                if (await reader.ReadAsync(cancellationToken))
                {
                    throw CreateLobMultipleRowsException();
                }

                if (cursorState is not null)
                {
                    throw LobValueCodec.CreateExpiredCursorForMissingValue(cursorState, "value_is_null");
                }

                stopwatch.Stop();
                var nullResponse = new
                {
                    column = new { name = columnName, dataType = sqlType },
                    kind = "null",
                    isNull = true,
                    totalLengthBytes = 0,
                    totalLengthCharacters = (int?)null,
                    sha256 = (string?)null,
                    cursor,
                    nextCursor = (string?)null,
                    hasMore = false,
                    partial = false,
                    truncated = false,
                    search = (object?)null,
                    parameters = parameterSpecs.Select(ToParameterSummary).ToArray(),
                    elapsedMs = stopwatch.ElapsedMilliseconds
                };
                EnsureLobResponseWithinLimit(nullResponse, source.QueryOptions, source.MeasureResponse);
                return nullResponse;
            }

            object result;
            if (IsBinaryLobType(sqlType))
            {
                if (normalizedSearchTerms.Length > 0)
                {
                    throw new SqlMcpException(
                        ErrorCodes.ConfigInvalid,
                        "read_lob searchTerms are supported only for text LOBs.",
                        $"dataType={sqlType}",
                        "Remove searchTerms or select a text LOB column.");
                }

                await using var stream = reader.GetStream(0);
                var scan = await LobValueCodec.ScanBinaryAsync(
                    stream,
                    effectiveOffset,
                    effectiveChunkSize,
                    maxLobBytes,
                    deferCursorBoundaryValidation: cursorState is not null,
                    cancellationToken);
                var identity = new LobValueIdentity(
                    "binary",
                    scan.TotalLengthBytes,
                    scan.TotalLengthBytes,
                    scan.Sha256,
                    "raw-bytes");
                LobValueCodec.ValidateCursorSource(cursorState, identity);
                LobValueCodec.ValidateDeferredCursorBoundary(
                    scan.BoundaryError,
                    effectiveOffset,
                    scan.TotalLengthBytes);
                var nextCursor = scan.Chunk.NextOffsetBytes is long nextOffset
                    ? LobValueCodec.EncodeCursor(new LobCursorState(
                        nextOffset,
                        fingerprint,
                        identity.IdentitySha256,
                        identity.IdentityEncoding,
                        identity.Kind,
                        identity.TotalLengthUnits,
                        identity.TotalLengthBytes))
                    : null;
                result = new
                {
                    column = new { name = columnName, dataType = sqlType },
                    kind = "binary",
                    isNull = false,
                    totalLengthBytes = scan.TotalLengthBytes,
                    totalLengthCharacters = (int?)null,
                    sha256 = scan.Sha256,
                    hashEncoding = "raw-bytes",
                    cursorIdentity = new
                    {
                        sha256 = identity.IdentitySha256,
                        identityEncoding = identity.IdentityEncoding,
                        identity.TotalLengthUnits,
                        identity.TotalLengthBytes
                    },
                    chunk = scan.Chunk,
                    cursor,
                    nextCursor,
                    hasMore = nextCursor is not null,
                    partial = nextCursor is not null || effectiveOffset > 0,
                    truncated = false,
                    chunkLimit = responseSafeChunkLimit,
                    maxLobMb = Limits.MaxLobMb,
                    search = (object?)null,
                    inspection = (object?)null,
                    parameters = parameterSpecs.Select(ToParameterSummary).ToArray()
                };
            }
            else if (IsTextLobType(sqlType))
            {
                using var textReader = reader.GetTextReader(0);
                var scan = await LobValueCodec.ScanTextAsync(
                    textReader,
                    effectiveOffset,
                    effectiveChunkSize,
                    maxLobBytes,
                    captureFullText: inspectBase64GzipXml,
                    deferCursorBoundaryValidation: cursorState is not null,
                    cancellationToken,
                    normalizedSearchTerms,
                    searchContextCharacters,
                    maxMatchesPerTerm,
                    searchResultByteBudget: Math.Min(262_144, Limits.MaxResultMb * 1024 * 1024 / 4));
                var identity = new LobValueIdentity(
                    "text",
                    scan.TotalLengthCharacters,
                    scan.TotalLengthUtf8Bytes,
                    scan.Sha256Utf16Le,
                    "utf-16le-code-units");
                LobValueCodec.ValidateCursorSource(cursorState, identity);
                LobValueCodec.ValidateDeferredCursorBoundary(
                    scan.BoundaryError,
                    effectiveOffset,
                    scan.TotalLengthCharacters);
                var nextCursor = scan.Chunk.NextOffsetCharacters is long nextOffset
                    ? LobValueCodec.EncodeCursor(new LobCursorState(
                        nextOffset,
                        fingerprint,
                        identity.IdentitySha256,
                        identity.IdentityEncoding,
                        identity.Kind,
                        identity.TotalLengthUnits,
                        identity.TotalLengthBytes))
                    : null;
                var isUnicodeSqlType = sqlType.StartsWith("n", StringComparison.OrdinalIgnoreCase);
                var inspection = inspectBase64GzipXml
                    ? ReportPayloadCodec.Inspect(
                        scan.FullText!,
                        Limits.MaxLobMb,
                        targetElementName,
                        targetAttributeName,
                        targetAttributeValue)
                    : null;
                result = new
                {
                    column = new { name = columnName, dataType = sqlType },
                    kind = "text",
                    isNull = false,
                    totalLengthBytes = scan.TotalLengthUtf8Bytes,
                    totalLengthCharacters = scan.TotalLengthCharacters,
                    sha256 = scan.Sha256Utf8,
                    hashEncoding = "utf-8",
                    cursorIdentity = new
                    {
                        sha256 = identity.IdentitySha256,
                        identityEncoding = identity.IdentityEncoding,
                        identity.TotalLengthUnits,
                        identity.TotalLengthBytes
                    },
                    databaseValueHash = new
                    {
                        sha256 = isUnicodeSqlType ? scan.Sha256Utf16Le : scan.Sha256Utf8,
                        encoding = isUnicodeSqlType ? "utf-16le" : scan.IsAscii ? "ascii" : "utf-8-normalized",
                        exactSqlStorageBytes = isUnicodeSqlType || scan.IsAscii
                    },
                    chunk = scan.Chunk,
                    cursor,
                    nextCursor,
                    hasMore = nextCursor is not null,
                    partial = nextCursor is not null || effectiveOffset > 0,
                    truncated = false,
                    chunkLimit = responseSafeChunkLimit,
                    maxLobMb = Limits.MaxLobMb,
                    search = scan.Search,
                    inspection,
                    parameters = parameterSpecs.Select(ToParameterSummary).ToArray()
                };
            }
            else
            {
                throw new SqlMcpException(
                    ErrorCodes.LobShapeInvalid,
                    "read_lob selected a non-LOB data type.",
                    $"dataType={sqlType}",
                    "Select an nvarchar/varchar/text/xml or varbinary/binary/image column.",
                    errorDetails: new { dataType = sqlType });
            }

            if (await reader.ReadAsync(cancellationToken))
            {
                throw CreateLobMultipleRowsException();
            }

            stopwatch.Stop();
            var response = new
            {
                value = result,
                summary = normalizedSearchTerms.Length > 0
                    ? "LOB value was hashed in full, searched across the complete text, and returned with bounded match contexts plus a resumable chunk."
                    : "LOB value was hashed in full and returned as a bounded, resumable chunk without MaxTextLength truncation.",
                elapsedMs = stopwatch.ElapsedMilliseconds
            };
            EnsureLobResponseWithinLimit(response, source.QueryOptions, source.MeasureResponse,
                source.QueryLogin, stopwatch.ElapsedMilliseconds);
            return response;
        }
    }

    private static bool IsBinaryLobType(string sqlType)
    {
        return sqlType.Contains("binary", StringComparison.OrdinalIgnoreCase)
               || sqlType.Equals("image", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTextLobType(string sqlType)
    {
        return sqlType.Contains("char", StringComparison.OrdinalIgnoreCase)
               || sqlType.Equals("text", StringComparison.OrdinalIgnoreCase)
               || sqlType.Equals("ntext", StringComparison.OrdinalIgnoreCase)
               || sqlType.Equals("xml", StringComparison.OrdinalIgnoreCase);
    }

    private static SqlMcpException CreateLobMultipleRowsException()
    {
        return new SqlMcpException(
            ErrorCodes.LobShapeInvalid,
            "read_lob query returned more than one row.",
            null,
            "Use a unique key predicate; TOP without a unique predicate is not a substitute for identity.",
            errorDetails: new { expectedRows = 1, actualRows = "more_than_one" });
    }

    private sealed record QueryResultColumnMetadata(
        int? ColumnOrdinal,
        string? Name,
        int? IsNullable,
        string? SystemTypeName,
        int? SystemTypeId,
        int? MaxLength,
        int? Precision,
        int? Scale,
        string? CollationName,
        int? ErrorNumber,
        int? ErrorSeverity,
        int? ErrorState,
        string? ErrorMessage);
}
