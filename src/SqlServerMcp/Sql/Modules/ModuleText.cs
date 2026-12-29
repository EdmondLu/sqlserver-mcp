using System.Data;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using static SqlServerMcp.Sql.ModuleSlices;

namespace SqlServerMcp.Sql;

internal static class ModuleText
{
    internal static readonly Regex SqlBatchSeparatorRegex = new(@"^\s*GO(?:\s+\d+)?\s*;?\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static readonly Regex SqlModuleCreateRegex = new(
        @"^\s*(?:CREATE\s+OR\s+ALTER|CREATE|ALTER)\s+(PROC(?:EDURE)?|FUNCTION|VIEW|TRIGGER)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static readonly Regex SqlSessionSetRegex = new(
        @"^\s*SET\s+(?:ANSI_NULLS|QUOTED_IDENTIFIER|NOCOUNT)\s+(?:ON|OFF)\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string NormalizeTextForComparison(string text)
    {
        return string.Join(
                "\n",
                SplitDefinitionLines(text.Trim('\uFEFF'))
                    .Select(line => line.TrimEnd()))
            .Trim();
    }

    internal static string NormalizeSqlModuleTextForComparison(string text)
    {
        return string.Join(
                "\n",
                BuildSqlModuleComparableLines(text).Select(line => line.Text))
            .Trim();
    }

    internal static string NormalizeSqlModuleTokens(string text, bool includeComments)
    {
        var comparable = NormalizeSqlModuleTextForComparison(text);
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        IList<ParseError> errors;
        var tokens = parser.GetTokenStream(new StringReader(comparable), out errors);
        if (errors.Count > 0)
        {
            return comparable;
        }

        return string.Join(
            "\n",
            tokens
                .Where(token => token.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.EndOfFile or TSqlTokenType.Go))
                .Where(token => includeComments
                    || token.TokenType is not (TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment))
                .Select(token =>
                {
                    var textValue = token.TokenType is TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral
                        ? token.Text
                        : token.Text.ToUpperInvariant();
                    return $"{token.TokenType}:{textValue}";
                }));
    }

    internal static ModuleBodyDifference? FindFirstBodyDifference(string databaseDefinition, string fileText)
    {
        var databaseLines = BuildSqlModuleComparableLines(databaseDefinition);
        var fileLines = BuildSqlModuleComparableLines(fileText);
        var maxLineCount = Math.Max(databaseLines.Length, fileLines.Length);
        for (var i = 0; i < maxLineCount; i++)
        {
            var databaseLine = i < databaseLines.Length ? databaseLines[i] : null;
            var fileLine = i < fileLines.Length ? fileLines[i] : null;
            if (string.Equals(databaseLine?.Text, fileLine?.Text, StringComparison.Ordinal))
            {
                continue;
            }

            return new ModuleBodyDifference(i + 1, databaseLine?.OriginalLineNumber, fileLine?.OriginalLineNumber);
        }

        return null;
    }

    private static SqlModuleComparableLine[] BuildSqlModuleComparableLines(string text)
    {
        var lines = SplitDefinitionLines(text.Trim('\uFEFF'))
            .Select((line, index) => new SqlModuleComparableLine(index + 1, line.TrimEnd()))
            .ToList();

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[0].Text))
        {
            lines.RemoveAt(0);
        }

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1].Text))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        while (lines.Count > 0
               && (SqlBatchSeparatorRegex.IsMatch(lines[0].Text)
                   || SqlSessionSetRegex.IsMatch(lines[0].Text)
                   || string.IsNullOrWhiteSpace(lines[0].Text)))
        {
            lines.RemoveAt(0);
        }

        while (lines.Count > 0
               && (SqlBatchSeparatorRegex.IsMatch(lines[^1].Text)
                   || string.IsNullOrWhiteSpace(lines[^1].Text)))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var moduleHeaderIndex = lines.FindIndex(line => SqlModuleCreateRegex.IsMatch(line.Text));
        if (moduleHeaderIndex > 0)
        {
            // Comments and deployment directives before CREATE/ALTER are batch wrapper,
            // not part of sys.sql_modules.definition.
            lines.RemoveRange(0, moduleHeaderIndex);
        }

        if (lines.Count > 0 && SqlModuleCreateRegex.IsMatch(lines[0].Text))
        {
            lines[0] = lines[0] with
            {
                Text = SqlModuleCreateRegex.Replace(lines[0].Text, match =>
                {
                    var objectType = match.Groups[1].Value.StartsWith("PROC", StringComparison.OrdinalIgnoreCase)
                        ? "PROCEDURE"
                        : Regex.Replace(match.Groups[1].Value.ToUpperInvariant(), @"\s+", " ");
                    return $"CREATE {objectType}";
                })
            };
        }

        return lines.ToArray();
    }
}
