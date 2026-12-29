
namespace SqlServerMcp.Sql;

internal sealed record ShowplanSummary(
    int StatementCount,
    decimal EstimatedTotalSubtreeCost,
    ShowplanOperatorCounts OperatorCounts,
    ShowplanRisk[] Risks,
    ShowplanStatementSummary[] Statements,
    ShowplanMemoryGrantSummary MemoryGrant,
    ShowplanWarningCounts WarningCounts,
    ShowplanOperatorSummary[] ExpensiveOperators,
    ShowplanMissingIndex[] MissingIndexes,
    ShowplanWarningSummary[] Warnings,
    string[] ParseErrors);

internal sealed record ShowplanOperatorCounts(
    int ScanCount,
    int KeyLookupCount,
    int SortCount,
    int HashMatchCount,
    int ParallelismCount,
    int MissingIndexCount,
    int ImplicitConversionCount,
    int ColumnSideImplicitConversionCount,
    int SeekPreservingImplicitConversionCount,
    int WarningCount);

internal sealed record ShowplanImplicitConversionCounts(
    int TotalCount,
    int ColumnSideCount,
    int SeekPreservingCount);

internal sealed record ShowplanRisk(
    string Code,
    string Severity,
    string Message,
    string Hint);

internal sealed record ShowplanStatementSummary(
    int Ordinal,
    string? StatementText,
    string? StatementType,
    decimal? EstimatedSubtreeCost,
    decimal? EstimatedRows,
    string? OptimizationLevel,
    string? OptimizationEarlyAbortReason,
    string? NonParallelPlanReason,
    string? CardinalityEstimationModelVersion);

internal sealed record ShowplanMemoryGrantSummary(
    int GrantNodeCount,
    long? MaxSerialRequiredMemoryKb,
    long? MaxSerialDesiredMemoryKb,
    long? MaxRequiredMemoryKb,
    long? MaxDesiredMemoryKb,
    long? MaxRequestedMemoryKb,
    long? MaxGrantedMemoryKb,
    long? MaxUsedMemoryKb,
    string[] FeedbackAdjustments);

internal sealed record ShowplanMemoryGrantNode(
    long? SerialRequiredMemoryKb,
    long? SerialDesiredMemoryKb,
    long? RequiredMemoryKb,
    long? DesiredMemoryKb,
    long? RequestedMemoryKb,
    long? GrantedMemoryKb,
    long? MaxUsedMemoryKb,
    string? IsMemoryGrantFeedbackAdjusted);

internal sealed record ShowplanWarningCounts(
    int SpillToTempDbCount,
    int PlanAffectingConvertCount,
    int ColumnsWithNoStatisticsCount,
    int NoJoinPredicateCount);

internal sealed record ShowplanOperatorSummary(
    int? NodeId,
    string? PhysicalOp,
    string? LogicalOp,
    decimal? EstimatedSubtreeCost,
    decimal? EstimatedRows,
    ShowplanObjectReference? Object);

internal sealed record ShowplanObjectReference(
    string? Database,
    string? Schema,
    string? Table,
    string? Index);

internal sealed record ShowplanMissingIndex(
    string? Database,
    string? Schema,
    string? Table,
    decimal? Impact,
    string[] EqualityColumns,
    string[] InequalityColumns,
    string[] IncludeColumns);

internal sealed record ShowplanWarningSummary(
    int? NodeId,
    string? PhysicalOp,
    string[] Details);
