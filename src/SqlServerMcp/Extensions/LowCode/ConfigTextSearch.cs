using System.Data;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{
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
    internal static (string Sql, SqlParameter[] Parameters, (string Column, string Kind)[] Columns) ConfigMatchQuery(
        TextSearchTargetOptions target, IReadOnlyList<string> terms, int limit, string? usableColumn, bool usableOnly,
        int snippetLength, int lockTimeout)
    {
        var columns = BuildTextSearchQueryColumns(target, "", "", "").Select(c => (c.Column, c.Kind)).ToArray();
        var candidates = columns.Select((c, i) =>
            $"({i}, CONVERT(nvarchar(max),src.{QuoteIdentifier(c.Column)}) COLLATE DATABASE_DEFAULT)");
        var parameters = new List<SqlParameter>
        {
            new("@limit", SqlDbType.Int) { Value = limit },
            new("@width", SqlDbType.Int) { Value = snippetLength }
        };
        var needles = new List<string>();
        for (var i = 0; i < terms.Count; i++)
        {
            if (terms[i].Length > 4000)
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Search terms cannot exceed 4000 UTF-16 code units.");
            needles.Add($"({i}, @term{i})");
            parameters.Add(new SqlParameter($"@term{i}", SqlDbType.NVarChar, 4000) { Value = terms[i] });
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
}
