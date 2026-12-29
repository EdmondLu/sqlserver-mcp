using System.Text.RegularExpressions;

namespace SqlServerMcp.Sql;

// Construct the original set together. Several patterns use the culture at construction
// time, so a later culture change must not affect a previously initialized metadata path.
internal static class MetadataPatterns
{
    internal static readonly Regex Sql207InvalidColumnRegex = new(
        @"(?:Invalid column name\s+'(?<value>[^']+)'|列名\s*'(?<value>[^']+)'\s*无效)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static readonly Regex QuotedReferenceRegex = new(
        @"'(?<value>[^']+)'",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static readonly Regex FallbackReferencedTableRegex = new(
        @"\b(?:FROM|JOIN)\s+(?<target>(?:\[(?:[^\]\r\n]|\]\])+\]|[\p{L}_][\p{L}\p{N}_$#@]*)(?:\s*\.\s*(?:\[(?:[^\]\r\n]|\]\])+\]|[\p{L}_][\p{L}\p{N}_$#@]*)?)*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static readonly Regex TempTableNameRegex = new(@"(?<![#\w])#[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);

    internal static readonly Regex SqlBatchSeparatorRegex = new(@"^\s*GO(?:\s+\d+)?\s*;?\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static readonly Regex SqlModuleCreateRegex = new(
        @"^\s*(?:CREATE\s+OR\s+ALTER|CREATE|ALTER)\s+(PROC(?:EDURE)?|FUNCTION|VIEW|TRIGGER)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static readonly Regex SqlSessionSetRegex = new(
        @"^\s*SET\s+(?:ANSI_NULLS|QUOTED_IDENTIFIER|NOCOUNT)\s+(?:ON|OFF)\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static readonly Regex SqlIdentifierCandidateRegex = new(
        @"\[[^\]\r\n]+\]|[@#]?[\p{L}_][\p{L}\p{N}_$#@]*",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
