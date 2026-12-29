using System.Text;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using static SqlServerMcp.Sql.ColumnSuggestions;
using static SqlServerMcp.Sql.ModuleRisk;

namespace SqlServerMcp.Sql;

internal static class ErrorReferences
{
    private static readonly Regex Sql207InvalidColumnRegex = new(
        @"(?:Invalid column name\s+'(?<value>[^']+)'|列名\s*'(?<value>[^']+)'\s*无效)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static readonly Regex QuotedReferenceRegex = new(
        @"'(?<value>[^']+)'",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex FallbackReferencedTableRegex = new(
        @"\b(?:FROM|JOIN)\s+(?<target>(?:\[(?:[^\]\r\n]|\]\])+\]|[\p{L}_][\p{L}\p{N}_$#@]*)(?:\s*\.\s*(?:\[(?:[^\]\r\n]|\]\])+\]|[\p{L}_][\p{L}\p{N}_$#@]*)?)*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static string[] ExtractInvalidColumnNames(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return [];
        }

        var matches = Sql207InvalidColumnRegex.Matches(message);
        if (matches.Count == 0)
        {
            matches = QuotedReferenceRegex.Matches(message);
        }

        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in matches)
        {
            var value = match.Groups["value"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
            {
                results.Add(value);
                if (results.Count >= MaxInvalidColumnsForErrorSuggestions)
                {
                    break;
                }
            }
        }

        return results.ToArray();
    }

    internal static IReadOnlyList<(string? Database, string? Schema, string Name)> ExtractReferencedObjectNames(
        string? sql, int? lineNumber = null)
        => ExtractReferencedObjectNames(sql, lineNumber, out _);

    internal static IReadOnlyList<(string? Database, string? Schema, string Name)> ExtractReferencedObjectNames(
        string? sql, int? lineNumber, out bool lineScoped)
    {
        lineScoped = false;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return [];
        }

        var results = new List<(string? Database, string? Schema, string Name)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cteNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var parser = new TSql180Parser(initialQuotedIdentifiers: true);
            using var reader = new StringReader(sql);
            var fragment = parser.Parse(reader, out _);
            if (lineNumber is > 0 && fragment is TSqlScript script)
            {
                var finder = new StatementAtLineVisitor(lineNumber.Value);
                script.Accept(finder);
                if (finder.Target is not null && finder.StatementCount > 1)
                {
                    fragment = finder.Target;
                    lineScoped = true;
                }
            }
            if (fragment is not null)
            {
                fragment.Accept(new ReferencedObjectCollector(results, seen, cteNames));
                results.RemoveAll(r => r.Database is null && r.Schema is null && cteNames.Contains(r.Name));
            }
        }
        catch
        {
            // Fall through to best-effort regex extraction when SQL is partially malformed.
        }

        if (!lineScoped && results.Count == 0)
        {
            foreach (Match match in FallbackReferencedTableRegex.Matches(sql))
            {
                if (!TryParseMultipartObjectReference(match.Groups["target"].Value, out var reference))
                {
                    continue;
                }

                var key = $"{reference.Database ?? "*"}.{reference.Schema ?? "*"}.{reference.Name}";
                if (seen.Add(key))
                {
                    results.Add(reference);
                }
            }
        }

        return results;
    }

    private sealed class StatementAtLineVisitor(int lineNumber) : TSqlFragmentVisitor
    {
        private bool _ambiguous;
        public int StatementCount { get; private set; }
        public TSqlStatement? Target { get; private set; }

        public override void Visit(TSqlStatement node)
        {
            StatementCount++;
            var tokens = node.ScriptTokenStream;
            if (tokens is null || node.FirstTokenIndex < 0 || node.LastTokenIndex < node.FirstTokenIndex
                || node.LastTokenIndex >= tokens.Count || tokens[node.FirstTokenIndex].Line > lineNumber)
            {
                return;
            }

            // Token lines mark their start. The final literal or quoted identifier can span lines.
            var last = tokens[node.LastTokenIndex];
            var endLine = last.Line + (last.Text?.Count(c => c == '\n') ?? 0);
            if (lineNumber > endLine || _ambiguous)
            {
                return;
            }

            // ScriptDom visits parents first. Prefer their nested statement, but a line shared
            // by sibling statements has no reliable owner without an error column.
            if (Target is not null && node.FirstTokenIndex > Target.LastTokenIndex)
            {
                _ambiguous = true;
                Target = null;
                return;
            }
            Target = node;
        }
    }

    private static bool TryParseMultipartObjectReference(
        string raw,
        out (string? Database, string? Schema, string Name) reference)
    {
        reference = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        var parts = new List<(string Value, bool WasBracketed)>(3);
        var index = 0;

        while (true)
        {
            while (index < trimmed.Length && char.IsWhiteSpace(trimmed[index]))
            {
                index++;
            }

            if (index < trimmed.Length && trimmed[index] == '[')
            {
                index++;
                var sb = new StringBuilder();
                var closed = false;
                while (index < trimmed.Length)
                {
                    if (trimmed[index] == ']')
                    {
                        if (index + 1 < trimmed.Length && trimmed[index + 1] == ']')
                        {
                            sb.Append(']');
                            index += 2;
                            continue;
                        }

                        index++;
                        closed = true;
                        break;
                    }

                    sb.Append(trimmed[index]);
                    index++;
                }

                if (!closed)
                {
                    return false;
                }

                while (index < trimmed.Length && char.IsWhiteSpace(trimmed[index]))
                {
                    index++;
                }

                if (index < trimmed.Length && trimmed[index] != '.')
                {
                    return false;
                }

                parts.Add((sb.ToString().Trim(), true));
            }
            else
            {
                var start = index;
                while (index < trimmed.Length && trimmed[index] != '.')
                {
                    if (trimmed[index] is '[' or ']')
                    {
                        return false;
                    }

                    index++;
                }

                parts.Add((trimmed[start..index].Trim(), false));
            }

            if (index >= trimmed.Length)
            {
                break;
            }

            index++;
        }

        if (parts.Count == 0 || parts.Count > 3)
        {
            return false;
        }

        string? database = null;
        string? schema = null;
        (string Value, bool WasBracketed) namePart;

        if (parts.Count == 1)
        {
            namePart = parts[0];
        }
        else if (parts.Count == 2)
        {
            if (string.IsNullOrWhiteSpace(parts[0].Value))
            {
                return false;
            }

            schema = parts[0].Value;
            namePart = parts[1];
        }
        else
        {
            if (string.IsNullOrWhiteSpace(parts[0].Value))
            {
                return false;
            }

            database = parts[0].Value;
            schema = string.IsNullOrWhiteSpace(parts[1].Value) ? null : parts[1].Value;
            namePart = parts[2];
        }

        var name = namePart.Value;
        if (string.IsNullOrWhiteSpace(name)
            || name.StartsWith('#')
            || name.StartsWith('@')
            || (!namePart.WasBracketed && SqlIdentifierKeywords.Contains(name)))
        {
            return false;
        }

        reference = (database, schema, name);
        return true;
    }

    private sealed class ReferencedObjectCollector : TSqlFragmentVisitor
    {
        private readonly List<(string? Database, string? Schema, string Name)> _results;
        private readonly HashSet<string> _seen;
        private readonly HashSet<string> _cteNames;

        public ReferencedObjectCollector(
            List<(string? Database, string? Schema, string Name)> results,
            HashSet<string> seen,
            HashSet<string> cteNames)
        {
            _results = results;
            _seen = seen;
            _cteNames = cteNames;
        }

        public override void ExplicitVisit(CommonTableExpression node)
        {
            if (!string.IsNullOrWhiteSpace(node.ExpressionName?.Value))
            {
                _cteNames.Add(node.ExpressionName.Value);
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(NamedTableReference node)
        {
            if (!string.IsNullOrWhiteSpace(node.SchemaObject?.ServerIdentifier?.Value))
            {
                base.ExplicitVisit(node);
                return;
            }

            var baseName = node.SchemaObject?.BaseIdentifier?.Value;
            if (!string.IsNullOrWhiteSpace(baseName)
                && !baseName.StartsWith('#')
                && !baseName.StartsWith('@'))
            {
                var databaseName = node.SchemaObject?.DatabaseIdentifier?.Value;
                var schemaName = node.SchemaObject?.SchemaIdentifier?.Value;
                var normalizedDatabase = string.IsNullOrWhiteSpace(databaseName) ? null : databaseName;
                var normalizedSchema = string.IsNullOrWhiteSpace(schemaName) ? null : schemaName;
                if (!(normalizedDatabase is null && normalizedSchema is null && _cteNames.Contains(baseName)))
                {
                    var key = $"{normalizedDatabase ?? "*"}.{normalizedSchema ?? "*"}.{baseName}";
                    if (_seen.Add(key))
                    {
                        _results.Add((normalizedDatabase, normalizedSchema, baseName));
                    }
                }
            }

            base.ExplicitVisit(node);
        }
    }
}

internal sealed record ReferencedDatabaseBatch(
    string Database,
    IReadOnlyList<(string? Schema, string Name)> Objects);
