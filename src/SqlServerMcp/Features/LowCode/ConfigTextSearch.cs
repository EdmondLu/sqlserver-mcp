using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SqlServerMcp.Configuration;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;
using static SqlServerMcp.Core.SearchPaging;
using static SqlServerMcp.Core.SqlText;
using static SqlServerMcp.Sql.TextSearchTargets;

namespace SqlServerMcp.Features.LowCode;

internal sealed partial class LowCodeService
{
    private static readonly string[] UsableColumnCandidates =
    [
        "usable",
        "is_usable",
        "enabled",
        "is_enabled",
        "enable",
        "is_enable",
        "active",
        "is_active"
    ];

    public async Task<object> SearchConfigTextAsync(
        string keyword,
        string? profile,
        int? limit,
        bool includeTargets,
        bool usableOnly,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var terms = SplitKeyword(keyword);
        if (terms.Count == 0)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "keyword is required.");
        }

        var targets = _target.TextSearch.Targets
            .Where(target => target.Enabled)
            .Where(target => string.IsNullOrWhiteSpace(profile)
                || string.Equals(target.Profile, profile, StringComparison.OrdinalIgnoreCase))
            .Where(IsValidTextSearchTarget)
            .ToArray();

        if (targets.Length == 0)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "No text search targets are configured for search_config_text.",
                string.IsNullOrWhiteSpace(profile) ? null : $"profile={profile}",
                "Select an enabled text search profile on the bound database.");
        }

        var effectiveLimit = _target.Limits.ClampRows(limit);
        var tables = targets.DistinctBy(t => BuildTargetKey(t.Schema, t.Table), StringComparer.OrdinalIgnoreCase).ToArray();
        var columnLookup = await LoadTextSearchTargetColumnsAsync(_reader, tables, cancellationToken);
        var fingerprint = ComputeSha256Hex(JsonSerializer.Serialize(new
        {
            tool = "search_config_text.v4", _target.ConnectionName, keyword, profile, usableOnly,
            sources = targets.Select(target => new
            {
                target,
                missing = BuildTextSearchTargetValidation(target, columnLookup).MissingColumns,
                usableColumn = FindUsableColumn(target, columnLookup)
            })
        }));
        var offset = _target.Paging.DecodeCursor(cursor, fingerprint);
        var result = await CollectConfigPageAsync(targets, columnLookup, offset, effectiveLimit, (target, take) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var usableColumn = FindUsableColumn(target, columnLookup);
            return SearchConfigTextTargetAsync(target, terms, take, usableColumn, usableOnly, cancellationToken);
        });
        var page = result.Items;
        var hasMore = result.HasMore;
        var incomplete = result.Coverage.Any(c => c.MissingColumns.Length > 0 || c.Status != "searched");
        var nextCursor = hasMore ? _target.Paging.EncodeCursor(offset + page.Length, fingerprint) : null;
        var hint = hasMore
            ? "Use nextRequest.cursor for more matches. Check coverage for skipped or unavailable columns."
            : incomplete ? "Some configuration sources were unavailable. Check coverage before excluding references." : null;

        return new
        {
            keyword,
            profile,
            includeTargets,
            usableOnly,
            configuredTargetCount = targets.Length,
            searchedTargetCount = result.Searched.Length,
            usableAwareTargetCount = result.Searched.Count(target => FindUsableColumn(target, columnLookup) is not null),
            searchedTargets = includeTargets
                ? result.Searched.Select(target => BuildTextSearchTargetSummary(target, FindUsableColumn(target, columnLookup))).ToArray()
                : null,
            incomplete,
            coverage = result.Coverage.GroupBy(c => c.Profile, StringComparer.OrdinalIgnoreCase).Select(group => new
            {
                profile = group.Key,
                configured = group.Count(),
                searched = group.Count(c => c.Status is "searched" or "partial" or "limit_reached"),
                fetched = group.Sum(c => c.Fetched),
                returned = group.Sum(c => c.Returned),
                hasMore = group.Sum(c => c.Fetched) > group.Sum(c => c.Consumed),
                notSearched = group.Count(c => c.Status == "not_searched"),
                unavailable = group.Count(c => c.Status is "missing_table_or_not_visible" or "missing_text_column" or "schema_changed"),
                sources = group.Where(c => includeTargets || c.Status != "searched").ToArray()
            }).ToArray(),
            items = page,
            count = page.Length,
            cursor,
            nextCursor,
            hasMore,
            truncated = hasMore,
            limit = effectiveLimit,
            resultInfo = BuildResultInfo(page.Length, effectiveLimit, hasMore, hint, hasMore ? "page" : null),
            nextRequest = hasMore
                ? new
                {
                    connection = _target.ConnectionName,
                    database = _target.Database,
                    keyword,
                    profile,
                    limit = effectiveLimit,
                    includeTargets,
                    usableOnly,
                    cursor = nextCursor
                }
                : null,
            hint
        };
    }

    internal sealed record ConfigSourceCoverage(string Profile, string Source, string Status,
        string[] MissingColumns, int Fetched, int Returned, int Consumed = 0);

    internal sealed record ConfigSearchPage(object[] Items, bool HasMore, ConfigSourceCoverage[] Coverage,
        TextSearchTargetOptions[] Searched);

    // Each profile contributes an ordered stream. The prefix of their round-robin
    // merge is independent of limit, even when the second page uses a new limit.
    internal static async Task<ConfigSearchPage> CollectConfigPageAsync(
        TextSearchTargetOptions[] targets, IReadOnlyDictionary<string, HashSet<string>> lookup,
        int offset, int limit, Func<TextSearchTargetOptions, int, Task<List<object>>> read)
    {
        if (offset > int.MaxValue - limit - 1)
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Invalid pagination offset.");

        var required = offset + limit + 1;
        var searched = new List<TextSearchTargetOptions>();
        var coverage = new List<ConfigSourceCoverage>();
        var streams = new List<List<(int Index, object Value)>>();
        foreach (var group in targets.GroupBy(t => t.Profile, StringComparer.OrdinalIgnoreCase))
        {
            var stream = new List<(int, object)>();
            streams.Add(stream);
            foreach (var target in group)
            {
                var validation = BuildTextSearchTargetValidation(target, lookup);
                var source = $"{target.Schema}.{target.Table}.{target.TextColumn}";
                var missing = validation.MissingColumns;
                var remaining = required - stream.Count;
                string status;
                var fetched = 0;
                if (!validation.TableExists)
                    status = "missing_table_or_not_visible";
                else if (missing.Contains(target.TextColumn, StringComparer.OrdinalIgnoreCase))
                    status = "missing_text_column";
                else if (remaining == 0)
                    status = "not_searched";
                else
                {
                    var effective = validation.Ok ? target : WithoutMissingColumns(target, missing);
                    try
                    {
                        var rows = await read(effective, remaining);
                        searched.Add(effective);
                        fetched = rows.Count;
                        stream.AddRange(rows.Select(row => (coverage.Count, row)));
                        status = fetched == remaining ? "limit_reached" : validation.Ok ? "searched" : "partial";
                    }
                    catch (SqlMcpException ex) when (ex.SqlErrorNumber is 207 or 208)
                    {
                        // Schema changed after the metadata lookup. Do not advance a
                        // supposedly complete search silently over this target.
                        status = "schema_changed";
                    }
                }
                coverage.Add(new(group.Key, source, status, missing, fetched, 0));
            }
        }

        var items = new List<object>();
        var seen = 0;
        for (var i = 0; streams.Any(stream => stream.Count > i); i++)
        {
            foreach (var stream in streams)
            {
                if (i >= stream.Count)
                    continue;
                if (items.Count == limit)
                    return new(items.ToArray(), true, coverage.ToArray(), searched.ToArray());
                var (index, item) = stream[i];
                var current = coverage[index];
                var skip = seen++ < offset;
                coverage[index] = current with
                {
                    Consumed = current.Consumed + 1,
                    Returned = current.Returned + (skip ? 0 : 1)
                };
                if (skip)
                    continue;
                items.Add(item);
            }
        }
        return new(items.ToArray(), false, coverage.ToArray(), searched.ToArray());
    }

    private static TextSearchTargetOptions WithoutMissingColumns(TextSearchTargetOptions target, string[] missing)
    {
        string? Existing(string? column) => missing.Contains(column, StringComparer.OrdinalIgnoreCase) ? null : column;
        return new TextSearchTargetOptions
        {
            Schema = target.Schema, Table = target.Table, TextColumn = target.TextColumn, Profile = target.Profile,
            ContentKind = target.ContentKind, ContentKindColumn = Existing(target.ContentKindColumn),
            NameColumn = Existing(target.NameColumn), KeyColumn = Existing(target.KeyColumn),
            CreatedAtColumn = Existing(target.CreatedAtColumn), CreatedByColumn = Existing(target.CreatedByColumn),
            UpdatedAtColumn = Existing(target.UpdatedAtColumn), UpdatedByColumn = Existing(target.UpdatedByColumn),
            LabelColumns = target.LabelColumns.Where(column => Existing(column) != null).ToArray()
        };
    }

    // Use the same SQL collation and character counting for both the hit and
    // its window. Only bounded metadata and excerpts cross the wire.
    internal static (string Sql, LowCodeParameter[] Parameters, (string Column, string Kind)[] Columns) ConfigMatchQuery(
        TextSearchTargetOptions target, IReadOnlyList<string> terms, int limit, string? usableColumn, bool usableOnly,
        int snippetLength, int lockTimeout)
    {
        var columns = BuildTextSearchQueryColumns(target, "", "", "").Select(c => (c.Column, c.Kind)).ToArray();
        var candidates = columns.Select((c, i) =>
            $"({i}, CONVERT(nvarchar(max),src.{QuoteIdentifier(c.Column)}) COLLATE DATABASE_DEFAULT)");
        var parameters = new List<LowCodeParameter>
        {
            new("@limit", SqlDbType.Int, limit),
            new("@width", SqlDbType.Int, snippetLength)
        };
        var needles = new List<string>();
        for (var i = 0; i < terms.Count; i++)
        {
            if (terms[i].Length > 4000)
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Search terms cannot exceed 4000 UTF-16 code units.");
            needles.Add($"({i}, @term{i})");
            parameters.Add(new LowCodeParameter($"@term{i}", SqlDbType.NVarChar, terms[i], 4000));
        }

        var text = $"CONVERT(nvarchar(max),src.{QuoteIdentifier(target.TextColumn)})";
        var labels = target.LabelColumns.Select((column, i) =>
            $"label_{i}={BuildNullableTextColumnExpression(column)}").ToArray();
        var usable = BuildUsableStateExpression(usableColumn);
        var where = usableOnly && usableColumn != null ? $"WHERE {usable}=1" : "";
        var order = new List<string>();
        if (usableColumn != null) order.Add("usable_state DESC");
        if (target.NameColumn != null) order.Add("name_value");
        if (target.KeyColumn != null) order.Add("key_value");
        else
        {
            if (target.UpdatedAtColumn != null) order.Add("updated_at_value DESC");
            order.Add(text);
            order.AddRange(target.LabelColumns.Select((_, i) => $"label_{i}"));
        }

        var sql = $"""
            SET LOCK_TIMEOUT {lockTimeout};
            SELECT TOP (@limit)
                key_value={BuildNullableTextColumnExpression(target.KeyColumn)},
                name_value={BuildNullableTextColumnExpression(target.NameColumn)},
                created_at_value={BuildNullableTextColumnExpression(target.CreatedAtColumn)},
                updated_at_value={BuildNullableTextColumnExpression(target.UpdatedAtColumn)},
                created_by_value={BuildNullableTextColumnExpression(target.CreatedByColumn)},
                updated_by_value={BuildNullableTextColumnExpression(target.UpdatedByColumn)},
                content_kind_value={BuildNullableTextColumnExpression(target.ContentKindColumn)},
                usable_value={BuildNullableTextColumnExpression(usableColumn)},
                usable_state={usable},
                {BuildOptionalSelectList(labels)}
                text_length=LEN({text}),
                text_preview=LEFT({text},@width),
                matched_snippet=SUBSTRING(h.body, CASE WHEN h.pos>@width/3 THEN h.pos-@width/3 ELSE 1 END,@width),
                match_start=h.pos, term_index=h.term_idx, column_index=h.col_idx
            FROM {QuoteIdentifier(target.Schema)}.{QuoteIdentifier(target.Table)} AS src
            CROSS APPLY
            (
                SELECT TOP (1) c.col_idx, n.term_idx, c.body, x.pos
                FROM (VALUES {string.Join(",", candidates)}) AS c(col_idx, body)
                CROSS JOIN (VALUES {string.Join(",", needles)}) AS n(term_idx, needle)
                CROSS APPLY (VALUES (CHARINDEX(n.needle,c.body))) AS x(pos)
                WHERE x.pos>0
                ORDER BY n.term_idx, c.col_idx
            ) AS h
            {where}
            ORDER BY {string.Join(", ", order)};
            """;
        return (sql, parameters.ToArray(), columns);
    }

    private async Task<List<object>> SearchConfigTextTargetAsync(
        TextSearchTargetOptions target,
        IReadOnlyList<string> terms,
        int limit,
        string? usableColumn,
        bool usableOnly,
        CancellationToken cancellationToken)
    {
        var (sql, parameters, columns) = ConfigMatchQuery(target, terms, limit, usableColumn, usableOnly,
            _target.TextSearch.SnippetLength, _target.Limits.LockTimeoutMs);
        var rows = await _reader.ReadAsync(
            sql,
            parameters,
            reader => new
            {
                KeyValue = reader.GetNullableString("key_value"),
                NameValue = reader.GetNullableString("name_value"),
                CreatedAt = reader.GetNullableString("created_at_value"),
                UpdatedAt = reader.GetNullableString("updated_at_value"),
                CreatedBy = reader.GetNullableString("created_by_value"),
                UpdatedBy = reader.GetNullableString("updated_by_value"),
                ContentKindValue = reader.GetNullableString("content_kind_value"),
                UsableValue = reader.GetNullableString("usable_value"),
                UsableState = reader.GetNullableInt32("usable_state"),
                LabelValues = BuildTextSearchLabelValues(reader, target.LabelColumns),
                TextLength = reader.GetNullableInt32("text_length"),
                MatchedSnippet = reader.GetNullableString("matched_snippet") ?? string.Empty,
                MatchStart = reader.GetNullableInt32("match_start"),
                Term = terms[reader.GetInt32(reader.GetOrdinal("term_index"))],
                Column = columns[reader.GetInt32(reader.GetOrdinal("column_index"))],
                TextPreview = reader.GetNullableString("text_preview") ?? string.Empty
            },
            cancellationToken);

        return rows
            .Select(row =>
            {
                var matchedSnippet = NormalizeSnippet(row.MatchedSnippet);
                var textSnippet = row.Column.Kind == "text" ? null : NormalizeSnippet(row.TextPreview);

                return new
                {
                    source = $"{target.Schema}.{target.Table}.{target.TextColumn}",
                    profile = target.Profile,
                    schema = target.Schema,
                    table = target.Table,
                    textColumn = target.TextColumn,
                    locator = new
                    {
                        keyColumn = NullIfWhiteSpace(target.KeyColumn),
                        keyValue = row.KeyValue,
                        nameColumn = NullIfWhiteSpace(target.NameColumn),
                        nameValue = row.NameValue,
                        labels = BuildTextSearchLabels(row.LabelValues)
                    },
                    audit = new
                    {
                        createdAtColumn = NullIfWhiteSpace(target.CreatedAtColumn),
                        createdAt = row.CreatedAt,
                        updatedAtColumn = NullIfWhiteSpace(target.UpdatedAtColumn),
                        updatedAt = row.UpdatedAt,
                        createdByColumn = NullIfWhiteSpace(target.CreatedByColumn),
                        createdBy = row.CreatedBy,
                        updatedByColumn = NullIfWhiteSpace(target.UpdatedByColumn),
                        updatedBy = row.UpdatedBy
                    },
                    contentKind = BuildContentKindInfo(
                        target.ContentKind,
                        target.ContentKindColumn,
                        row.ContentKindValue,
                        row.TextPreview),
                    usable = usableColumn is null
                        ? null
                        : new
                        {
                            column = usableColumn,
                            value = row.UsableValue,
                            isUsable = row.UsableState is null
                                ? (bool?)null
                                : row.UsableState == 1
                        },
                    textLength = row.TextLength,
                    matchColumn = row.Column.Column,
                    matchKind = row.Column.Kind,
                    matchedTerm = row.Term,
                    matchStart = row.MatchStart,
                    matchLength = row.Term.Length,
                    matchedSnippet,
                    textSnippet
                };
            })
            .Cast<object>()
            .ToList();
    }

    private static string BuildNullableTextColumnExpression(string? column)
    {
        return string.IsNullOrWhiteSpace(column)
            ? "CONVERT(NVARCHAR(4000), NULL)"
            : $"CONVERT(NVARCHAR(4000), {QuoteIdentifier(column!)})";
    }

    private static string BuildOptionalSelectList(IReadOnlyList<string> selectItems)
    {
        return selectItems.Count == 0
            ? string.Empty
            : string.Join(
                Environment.NewLine,
                selectItems.Select(item => $"                           {item},"));
    }

    internal static string? FindUsableColumn(
        TextSearchTargetOptions target,
        IReadOnlyDictionary<string, HashSet<string>> columnLookup)
    {
        if (!columnLookup.TryGetValue(BuildTargetKey(target.Schema, target.Table), out var columns))
        {
            return null;
        }

        return UsableColumnCandidates.FirstOrDefault(columns.Contains);
    }

    private static string BuildUsableStateExpression(string? usableColumn)
    {
        if (string.IsNullOrWhiteSpace(usableColumn))
        {
            return "CONVERT(INT, NULL)";
        }

        var value = BuildNullableTextColumnExpression(usableColumn);
        var normalized = $"UPPER(LTRIM(RTRIM({value})))";
        return $"""
               CASE
                   WHEN TRY_CONVERT(INT, {value}) = 1 THEN 1
                   WHEN {normalized} IN (N'TRUE', N'Y', N'YES', N'ON', N'ENABLE', N'ENABLED', N'ACTIVE', N'是', N'启用', N'有效') THEN 1
                   WHEN TRY_CONVERT(INT, {value}) = 0 THEN 0
                   WHEN {normalized} IN (N'FALSE', N'N', N'NO', N'OFF', N'DISABLE', N'DISABLED', N'INACTIVE', N'否', N'停用', N'无效') THEN 0
                   ELSE NULL
               END
               """;
    }

    private static object BuildTextSearchTargetSummary(TextSearchTargetOptions target, string? usableColumn)
    {
        return new
        {
            target.Profile,
            target.Schema,
            target.Table,
            target.TextColumn,
            target.KeyColumn,
            target.NameColumn,
            target.LabelColumns,
            target.CreatedAtColumn,
            target.UpdatedAtColumn,
            target.CreatedByColumn,
            target.UpdatedByColumn,
            target.ContentKind,
            target.ContentKindColumn,
            usableColumn,
            searchableColumns = BuildTextSearchMatchColumnNames(target)
        };
    }

    private static TextSearchQueryColumn[] BuildTextSearchQueryColumns(
        TextSearchTargetOptions target,
        string textExpression,
        string keyExpression,
        string nameExpression)
    {
        var columns = new List<TextSearchQueryColumn>
        {
            new(target.TextColumn, "text", textExpression)
        };

        if (!string.IsNullOrWhiteSpace(target.NameColumn))
        {
            columns.Add(new(target.NameColumn!, "name", nameExpression));
        }

        foreach (var column in target.LabelColumns)
        {
            columns.Add(new(column, "label", BuildNullableTextColumnExpression(column)));
        }

        if (!string.IsNullOrWhiteSpace(target.KeyColumn))
        {
            columns.Add(new(target.KeyColumn!, "key", keyExpression));
        }

        return columns
            .GroupBy(column => column.Column, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    private static string[] BuildTextSearchMatchColumnNames(TextSearchTargetOptions target)
    {
        return BuildTextSearchQueryColumns(
                target,
                QuoteIdentifier(target.TextColumn),
                string.IsNullOrWhiteSpace(target.KeyColumn) ? string.Empty : QuoteIdentifier(target.KeyColumn!),
                string.IsNullOrWhiteSpace(target.NameColumn) ? string.Empty : QuoteIdentifier(target.NameColumn!))
            .Select(column => column.Column)
            .ToArray();
    }

    private static TextSearchLabelValue[] BuildTextSearchLabelValues(
        DbDataReader reader,
        IReadOnlyList<string> labelColumns)
    {
        return labelColumns
            .Select((column, index) => new TextSearchLabelValue(column, reader.GetNullableString($"label_{index}")))
            .ToArray();
    }

    private static object[] BuildTextSearchLabels(IReadOnlyList<TextSearchLabelValue> labels)
    {
        return labels
            .Where(label => !string.IsNullOrWhiteSpace(label.Value))
            .Select(label => new
            {
                column = label.Column,
                value = label.Value
            })
            .Cast<object>()
            .ToArray();
    }

    internal static TextSearchMatch? FindTextSearchMatch(
        IReadOnlyList<string> terms,
        IReadOnlyList<TextSearchMatchInput> inputs)
    {
        foreach (var term in terms.Where(term => !string.IsNullOrWhiteSpace(term)))
        {
            foreach (var input in inputs)
            {
                if (string.IsNullOrEmpty(input.Value))
                {
                    continue;
                }

                var index = input.Value.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (index >= 0)
                {
                    return new TextSearchMatch(
                        input.Column,
                        input.Kind,
                        term,
                        index + 1,
                        term.Length,
                        input.Value);
                }
            }
        }

        return null;
    }

    internal static string BuildTextSearchSnippet(string text, int matchStart, int matchLength, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var normalizedMaxLength = Math.Clamp(maxLength, 20, 4000);
        var zeroBasedStart = Math.Clamp(matchStart - 1, 0, text.Length - 1);
        var before = normalizedMaxLength / 3;
        var start = Math.Max(0, zeroBasedStart - before);
        var length = Math.Min(normalizedMaxLength, text.Length - start);
        var snippet = text.Substring(start, length);
        return NormalizeSnippet(snippet);
    }

    internal static object BuildContentKindInfo(
        string? configuredKind,
        string? contentKindColumn,
        string? contentKindValue,
        string textSample)
    {
        var configured = NullIfWhiteSpace(configuredKind);
        var columnValue = NullIfWhiteSpace(contentKindValue);
        var detected = DetectContentKind(textSample);
        return new
        {
            effective = configured ?? columnValue ?? detected,
            configured,
            column = NullIfWhiteSpace(contentKindColumn),
            columnValue,
            detected
        };
    }

    internal static string DetectContentKind(string text)
    {
        var sample = text.Trim();
        if (sample.Length == 0)
        {
            return "text";
        }

        if ((sample.StartsWith('{') && sample.EndsWith('}'))
            || (sample.StartsWith('[') && sample.EndsWith(']')))
        {
            return "json";
        }

        if (sample.StartsWith('<'))
        {
            return sample.Contains("<html", StringComparison.OrdinalIgnoreCase)
                ? "html"
                : "xml";
        }

        if (Regex.IsMatch(sample, @"\b(SELECT|WITH|INSERT|UPDATE|DELETE|MERGE|EXEC|FROM|JOIN|WHERE)\b", RegexOptions.IgnoreCase))
        {
            return "sql";
        }

        if (Regex.IsMatch(sample, @"\b(function|const|let|var|return|async|await)\b|=>|\$\(", RegexOptions.IgnoreCase))
        {
            return "javascript";
        }

        return "text";
    }

    private static string? NullIfWhiteSpace(string? text)
    {
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string NormalizeSnippet(string text)
    {
        return string.Join(" ", text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
    }

    private sealed record TextSearchQueryColumn(string Column, string Kind, string Expression);

    private sealed record TextSearchLabelValue(string Column, string? Value);

    internal sealed record TextSearchMatchInput(string Column, string Kind, string? Value);

    internal sealed record TextSearchMatch(
        string Column,
        string Kind,
        string Term,
        int Start,
        int Length,
        string Value);

}

internal static class LowCodeColumns
{
    internal static string? GetNullableString(this DbDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : Convert.ToString(reader.GetValue(ordinal));
    }

    internal static int? GetNullableInt32(this DbDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }
}
