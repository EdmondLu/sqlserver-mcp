
namespace SqlServerMcp.Sql;

internal static class ShowplanRiskAnalysis
{
    internal static ShowplanRisk[] BuildShowplanRisks(
        ShowplanOperatorCounts counts,
        ShowplanWarningCounts warningCounts,
        ShowplanMemoryGrantSummary memoryGrant,
        IReadOnlyList<ShowplanStatementSummary> statements)
    {
        var risks = new List<ShowplanRisk>();

        if (counts.MissingIndexCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "missing_index",
                "high",
                $"Plan reports {counts.MissingIndexCount} missing index suggestion(s).",
                "Review the suggested keys/includes against workload and write cost before creating indexes."));
        }

        if (counts.ImplicitConversionCount > 0)
        {
            var isHighRisk = warningCounts.PlanAffectingConvertCount > 0
                             || counts.ColumnSideImplicitConversionCount > 0;
            var preservesSeeks = !isHighRisk
                                 && counts.SeekPreservingImplicitConversionCount == counts.ImplicitConversionCount;
            risks.Add(new ShowplanRisk(
                "implicit_conversion",
                isHighRisk ? "high" : preservesSeeks ? "info" : "medium",
                isHighRisk
                    ? $"Plan reports {counts.ImplicitConversionCount} implicit conversion(s), including a column-side or plan-affecting conversion."
                    : preservesSeeks
                        ? $"Plan reports {counts.ImplicitConversionCount} non-plan-affecting implicit conversion(s) while retaining index seek operators."
                        : $"Plan reports {counts.ImplicitConversionCount} implicit conversion(s) without a column-side or PlanAffectingConvert signal.",
                isHighRisk
                    ? "Align parameter, variable, and indexed-column data types; column-side conversions can block seeks or distort estimates."
                    : preservesSeeks
                        ? "Treat this as informational unless runtime evidence shows regressions; the estimated plan still preserves index seeks."
                        : "Review the converted expression and runtime plan before changing types; no direct seek-blocking signal was detected."));
        }

        if (counts.ScanCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "scan",
                "medium",
                $"Plan contains {counts.ScanCount} scan operator(s).",
                "Validate expected selectivity; add predicates or indexes only when the scan is not intentional."));
        }

        if (counts.KeyLookupCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "key_lookup",
                "medium",
                $"Plan contains {counts.KeyLookupCount} key lookup operator(s).",
                "If lookups run many times, consider covering needed columns in an existing index."));
        }

        if (counts.SortCount + counts.HashMatchCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "sort_or_hash",
                "medium",
                $"Plan contains {counts.SortCount} sort and {counts.HashMatchCount} hash match operator(s).",
                "Check memory grant, row estimates, and whether join/order keys can be supported by indexes."));
        }

        if (counts.WarningCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "warning",
                "medium",
                $"Plan contains {counts.WarningCount} warning node(s).",
                "Inspect warnings for spills, no-join-predicate, cardinality, or conversion issues."));
        }

        if (warningCounts.SpillToTempDbCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "spill_to_tempdb",
                "high",
                $"Plan reports {warningCounts.SpillToTempDbCount} spill-to-tempdb warning(s).",
                "Check memory grant, row estimates, sort/hash operators, and whether supporting indexes can reduce spill risk."));
        }

        if (warningCounts.NoJoinPredicateCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "no_join_predicate",
                "high",
                $"Plan reports {warningCounts.NoJoinPredicateCount} no-join-predicate warning(s).",
                "Verify join conditions; accidental cross joins can explode row counts."));
        }

        var earlyAbortCount = statements.Count(statement => !string.IsNullOrWhiteSpace(statement.OptimizationEarlyAbortReason));
        if (earlyAbortCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "optimizer_early_abort",
                "medium",
                $"Plan reports {earlyAbortCount} statement(s) with optimizer early-abort reason.",
                "Inspect optimizationEarlyAbortReason; timeout or memory-limit reasons can mean the chosen plan is not fully optimized."));
        }

        if ((memoryGrant.MaxSerialDesiredMemoryKb ?? 0) >= 102_400
            || (memoryGrant.MaxDesiredMemoryKb ?? 0) >= 102_400
            || (memoryGrant.MaxRequestedMemoryKb ?? 0) >= 102_400)
        {
            risks.Add(new ShowplanRisk(
                "large_memory_grant",
                "medium",
                "Plan has a large estimated memory grant.",
                "Review sort/hash operators, estimated rows, and available indexes; large grants can reduce concurrency."));
        }

        if (counts.ParallelismCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "parallelism",
                "info",
                $"Plan contains {counts.ParallelismCount} parallelism operator(s).",
                "Parallelism is not necessarily bad; review only if the query is unexpectedly expensive or blocking."));
        }

        return risks.ToArray();
    }
}
