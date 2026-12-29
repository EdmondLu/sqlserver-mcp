using SqlServerMcp.Core;

namespace SqlServerMcp.Sql;

internal sealed record ModuleDefinitionSlice(
    string Definition,
    int TotalLines,
    int? StartLine,
    int? EndLine,
    int SelectedLineCount,
    bool IsPartial,
    bool Truncated,
    string Reason,
    int ContextLines,
    int[] MatchedLines,
    ModuleDefinitionSliceSegment[] Slices)
{
    internal int? NextRangeStart { get; init; }
    public string[] Keywords { get; init; } = [];
    public bool KeywordsTruncated { get; init; }
    public int BeforeLines { get; init; }
    public int AfterLines { get; init; }
    public int? MaxMatches { get; init; }
    public int? TotalMatchingLines { get; init; }
    public bool MatchesTruncated { get; init; }
}

internal sealed record ModuleDefinitionSliceSegment(
    int StartLine,
    int EndLine,
    int LineCount);

internal sealed record ModuleDefinitionInfo(
    string Schema,
    string Name,
    string Type,
    string TypeDesc,
    DateTime CreateDate,
    DateTime ModifyDate,
    bool? HasViewDefinition,
    bool? IsEncrypted,
    string Definition);

internal sealed record UsageModuleSource(
    string Schema,
    string Name,
    string Type,
    string TypeDesc,
    string Definition,
    DateTime ModifyDate,
    int ObjectId = 0,
    string TypeCode = "",
    int[]? LineStartOffsets = null) : IVersionedModule;

internal sealed record UsageMatch(
    string SourceKind,
    string Schema,
    string ObjectName,
    string ObjectType,
    string ObjectTypeDesc,
    string MatchKind,
    string MatchedText,
    int? LineNumber,
    int? ColumnNumber,
    string Context,
    double Confidence,
    int? ColumnOrdinal);
