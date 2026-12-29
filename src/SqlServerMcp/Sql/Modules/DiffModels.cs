
namespace SqlServerMcp.Sql;

internal sealed record ModuleCompareDatabaseInfo(
    DateTime CreateDate,
    DateTime ModifyDate,
    int DefinitionLength,
    int LineCount,
    string Sha256,
    string NormalizedSha256,
    string SqlNormalizedSha256);

internal sealed record ModuleCompareFileInfo(
    string Path,
    long LengthBytes,
    DateTime LastWriteTime,
    int TextLength,
    int LineCount,
    string Sha256,
    string NormalizedSha256,
    string SqlNormalizedSha256);

internal sealed record ModuleFileComparisonResult(
    string Schema,
    string Name,
    string Type,
    string TypeDesc,
    ModuleCompareDatabaseInfo Database,
    ModuleCompareFileInfo File,
    bool ExactMatch,
    bool NormalizedMatch,
    bool SqlNormalizedMatch,
    bool BodyMatch,
    bool SemanticMatch,
    string DifferenceKind,
    ModuleDeploymentRisk DeploymentRisk,
    string[] IgnoredWrapperDifferences,
    ModuleBodyDifference? FirstBodyDifference,
    ModuleChangedLineSummary ChangedLineSummary,
    string Summary,
    ModuleFileDiff Diff,
    string[] NextActions);

internal sealed record ModuleChangedLineSummary(
    int Database,
    int File,
    int Returned);

internal sealed record ModuleBodyDifference(
    int BodyLine,
    int? DatabaseLine,
    int? FileLine);

internal sealed record ModuleFileDiff(
    bool Equal,
    int? FirstDifferentLine,
    int DatabaseChangedLineCount,
    int FileChangedLineCount,
    string Mode,
    bool Truncated,
    int TotalHunkCount,
    int ReturnedHunkCount,
    int OmittedHunkCount,
    ModuleFileDiffHunk[] Hunks);

internal sealed record ModuleDeploymentRisk(
    string Level,
    bool PotentialProductionRegression,
    string[] ReasonCodes,
    string Message,
    int TotalHunkCount,
    int ReturnedHunkCount,
    int OmittedHunkCount,
    ModuleRiskIdentifierSummary AffectedIdentifiers,
    ModuleRiskIdentifierSummary TargetOnlyIdentifiers,
    ModuleRiskIdentifierSummary LocalOnlyIdentifiers);

internal sealed record ModuleRiskIdentifierSummary(
    int TotalCount,
    int ReturnedCount,
    int OmittedCount,
    string[] Identifiers);

internal sealed record DiffOutputOptions(
    string Mode,
    int ContextLines,
    int MaxHunks,
    int MaxDiffLinesPerSide,
    bool IncludeLines);

internal sealed record SqlModuleComparableLine(int OriginalLineNumber, string Text);

internal sealed record ModuleFileDiffHunk(
    int DatabaseStartLine,
    int DatabaseEndLine,
    int FileStartLine,
    int FileEndLine,
    bool DatabaseLinesTruncated,
    bool FileLinesTruncated,
    ModuleFileDiffLine[] DatabaseLines,
    ModuleFileDiffLine[] FileLines);

internal sealed record ModuleFileDiffLine(int LineNumber, string Text, bool Changed);

internal sealed record DiffChangeSegment(
    int DatabaseStartIndex,
    int DatabaseEndIndex,
    int FileStartIndex,
    int FileEndIndex)
{
    public int DatabaseStartLine => DatabaseStartIndex + 1;
    public int DatabaseEndLine => DatabaseEndIndex + 1;
    public int FileStartLine => FileStartIndex + 1;
    public int FileEndLine => FileEndIndex + 1;
    public int DatabaseChangedLineCount => Math.Max(0, DatabaseEndIndex - DatabaseStartIndex + 1);
    public int FileChangedLineCount => Math.Max(0, FileEndIndex - FileStartIndex + 1);
    public int DatabaseDisplayLine => DatabaseChangedLineCount > 0 ? DatabaseStartLine : Math.Max(1, DatabaseStartLine - 1);
    public int FileDisplayLine => FileChangedLineCount > 0 ? FileStartLine : Math.Max(1, FileStartLine - 1);
}
