using System.Data;
using System.Text.RegularExpressions;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

internal static class UsageSearch
{
    internal static UsageMatch[] AnalyzeUsageMatches(
        UsageModuleSource source,
        string searchText,
        string? schema,
        string matchMode)
    {
        var matches = new List<UsageMatch>();
        var definition = source.Definition;
        var normalizedMode = NormalizeUsageMatchMode(matchMode);
        IEnumerable<(int Index, int Length, string Value)> occurrences;

        if (normalizedMode == "regex")
        {
            Regex regex;
            try
            {
                regex = new Regex(
                    searchText,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(250));
            }
            catch (ArgumentException ex)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "Invalid find_usage regular expression.",
                    ex.Message,
                    "Pass a valid .NET regular expression in name.");
            }

            try
            {
                occurrences = regex.Matches(definition)
                    .Cast<Match>()
                    .Where(match => match.Success && match.Length > 0)
                    .Take(100)
                    .Select(match => (match.Index, match.Length, match.Value))
                    .ToArray();
            }
            catch (RegexMatchTimeoutException ex)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "find_usage regular expression timed out.",
                    ex.Message,
                    "Use a simpler expression without catastrophic backtracking.");
            }
        }
        else
        {
            occurrences = FindLiteralOccurrences(definition, searchText)
                .Take(100)
                .Select(index => (index, searchText.Length, definition.Substring(index, searchText.Length)))
                .ToArray();
        }

        foreach (var occurrence in occurrences)
        {
            var (lineNumber, columnNumber, context) = LocateTextMatch(
                definition,
                occurrence.Index,
                source.LineStartOffsets);
            var isDynamicSql = IsInsideSqlString(definition, occurrence.Index);
            var isComment = IsInsideSqlComment(definition, occurrence.Index);
            var isTwoPart = IsTwoPartIdentifierMatch(definition, occurrence.Index, occurrence.Length, schema);
            var isIdentifier = IsIdentifierBoundaryMatch(definition, occurrence.Index, occurrence.Length);
            var isDeclaration = Regex.IsMatch(
                context,
                @"^\s*(?:CREATE\s+OR\s+ALTER|CREATE|ALTER)\s+(?:PROC(?:EDURE)?|FUNCTION|VIEW|TRIGGER)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var (matchKind, confidence) = normalizedMode switch
            {
                "regex" => ("regex", 0.70),
                "exact_text" => ("exact_text", 0.90),
                "contains" => ("contains", 0.50),
                "exact_identifier" when isComment => (string.Empty, 0),
                "exact_identifier" when isTwoPart => ("two_part_identifier", 0.99),
                "exact_identifier" when isIdentifier => ("identifier", 0.95),
                "exact_identifier" => (string.Empty, 0),
                _ when isComment => ("comment_text", 0.20),
                _ when isDeclaration => ("module_declaration", 0.85),
                _ when isTwoPart => ("two_part_identifier", 0.99),
                _ when isIdentifier && !isDynamicSql => ("identifier", 0.95),
                _ when isDynamicSql => ("dynamic_sql_string", 0.75),
                _ => ("text_contains", 0.40)
            };

            if (matchKind.Length == 0)
            {
                continue;
            }

            matches.Add(new UsageMatch(
                "module",
                source.Schema,
                source.Name,
                source.Type,
                source.TypeDesc,
                matchKind,
                occurrence.Value,
                lineNumber,
                columnNumber,
                context,
                confidence,
                null));
        }

        return matches.ToArray();
    }

    internal static string NormalizeUsageMatchMode(string? matchMode)
    {
        var normalized = string.IsNullOrWhiteSpace(matchMode)
            ? "ranked"
            : matchMode.Trim().ToLowerInvariant();
        if (normalized is not ("ranked" or "exact_identifier" or "exact_text" or "contains" or "regex"))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid find_usage matchMode.",
                matchMode,
                "Use exact_identifier, exact_text, contains, or regex; omit matchMode for ranked matching.");
        }

        return normalized;
    }

    private static IEnumerable<int> FindLiteralOccurrences(string text, string value)
    {
        if (value.Length == 0)
        {
            yield break;
        }

        var start = 0;
        while (start <= text.Length - value.Length)
        {
            var index = text.IndexOf(value, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                yield break;
            }

            yield return index;
            start = index + Math.Max(1, value.Length);
        }
    }

    private static (int LineNumber, int ColumnNumber, string Context) LocateTextMatch(
        string text,
        int index,
        int[]? lineStartOffsets)
    {
        var offsets = lineStartOffsets is { Length: > 0 }
            ? lineStartOffsets
            : BuildLineStartOffsets(text);
        var lineIndex = Array.BinarySearch(offsets, index);
        if (lineIndex < 0)
        {
            lineIndex = Math.Max(0, ~lineIndex - 1);
        }

        var lineNumber = lineIndex + 1;
        var lineStart = offsets[lineIndex];
        var lineEnd = lineIndex + 1 < offsets.Length
            ? Math.Max(lineStart, offsets[lineIndex + 1] - 1)
            : text.Length;
        var context = text[lineStart..lineEnd].TrimEnd('\r');
        if (context.Length > 500)
        {
            var relativeIndex = Math.Max(0, index - lineStart);
            var snippetStart = Math.Max(0, relativeIndex - 200);
            var snippetLength = Math.Min(500, context.Length - snippetStart);
            context = context.Substring(snippetStart, snippetLength);
        }

        return (lineNumber, index - lineStart + 1, context);
    }

    internal static int[] BuildLineStartOffsets(string text)
    {
        var offsets = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' && i + 1 < text.Length)
            {
                offsets.Add(i + 1);
            }
        }

        return offsets.ToArray();
    }

    private static bool IsInsideSqlString(string text, int index)
    {
        var inside = false;
        for (var i = 0; i < index; i++)
        {
            if (text[i] != '\'')
            {
                continue;
            }

            if (i + 1 < index && text[i + 1] == '\'')
            {
                i++;
                continue;
            }

            inside = !inside;
        }

        return inside;
    }

    private static bool IsInsideSqlComment(string text, int index)
    {
        var inString = false;
        var inLineComment = false;
        var inBlockComment = false;
        for (var i = 0; i < index; i++)
        {
            if (inLineComment)
            {
                if (text[i] == '\n')
                {
                    inLineComment = false;
                }

                continue;
            }

            if (inBlockComment)
            {
                if (text[i] == '*' && i + 1 < index && text[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (text[i] == '\'')
            {
                if (inString && i + 1 < index && text[i + 1] == '\'')
                {
                    i++;
                    continue;
                }

                inString = !inString;
                continue;
            }

            if (inString || i + 1 >= index)
            {
                continue;
            }

            if (text[i] == '-' && text[i + 1] == '-')
            {
                inLineComment = true;
                i++;
            }
            else if (text[i] == '/' && text[i + 1] == '*')
            {
                inBlockComment = true;
                i++;
            }
        }

        return inLineComment || inBlockComment;
    }

    private static bool IsTwoPartIdentifierMatch(
        string text,
        int index,
        int length,
        string? schema)
    {
        var windowStart = Math.Max(0, index - 180);
        var windowEnd = Math.Min(text.Length, index + length + 4);
        var window = text[windowStart..windowEnd];
        var schemaPattern = string.IsNullOrWhiteSpace(schema)
            ? @"\[?[A-Za-z_][A-Za-z0-9_$#]*\]?"
            : $@"\[?{Regex.Escape(schema.Trim())}\]?";
        var pattern = $@"(?<![A-Za-z0-9_$#]){schemaPattern}\s*\.\s*(?<target>\[?{Regex.Escape(text.Substring(index, length))}\]?)(?![A-Za-z0-9_$#])";
        return Regex.Matches(window, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Cast<Match>()
            .Any(match =>
            {
                var target = match.Groups["target"];
                var targetStart = windowStart + target.Index;
                var targetEnd = targetStart + target.Length;
                return index >= targetStart && index + length <= targetEnd;
            });
    }

    private static bool IsIdentifierBoundaryMatch(string text, int index, int length)
    {
        var left = index;
        var right = index + length;
        if (left > 0 && text[left - 1] == '[')
        {
            left--;
        }

        if (right < text.Length && text[right] == ']')
        {
            right++;
        }

        var leftBoundary = left == 0 || !IsSqlIdentifierCharacter(text[left - 1]);
        var rightBoundary = right >= text.Length || !IsSqlIdentifierCharacter(text[right]);
        return leftBoundary && rightBoundary;
    }

    private static bool IsSqlIdentifierCharacter(char value)
    {
        return char.IsLetterOrDigit(value) || value is '_' or '$' or '#';
    }

    internal static string BuildSnippet(string definition, string keyword)
    {
        if (string.IsNullOrEmpty(definition))
        {
            return string.Empty;
        }

        var compact = string.Join(" ", definition.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
        var index = compact.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return compact.Length <= 240 ? compact : string.Concat(compact.AsSpan(0, 240), "...");
        }

        var start = Math.Max(0, index - 100);
        var length = Math.Min(240, compact.Length - start);
        var prefix = start > 0 ? "..." : string.Empty;
        var suffix = start + length < compact.Length ? "..." : string.Empty;
        return string.Concat(prefix, compact.AsSpan(start, length), suffix);
    }
}
