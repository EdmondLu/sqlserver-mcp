using SqlServerMcp.Sql;
using static SqlServerMcp.Sql.ModuleOutline;
using static SqlServerMcp.Sql.ModuleSlices;
using static SqlServerMcp.Sql.TemporaryTables;

namespace SqlServerMcp.Features;

internal sealed class ModuleDefinitionService(IModuleReader reader, int maxRows, Action<object, string?> ensureBudget)
{
    internal async Task<object> GetModuleDefinitionAsync(
        string schema,
        string name,
        string? keyword,
        string[]? keywords,
        int? startLine,
        int? endLine,
        int? contextLines,
        int? beforeLines,
        int? afterLines,
        int? maxMatches,
        int? occurrence,
        bool collapseOverlaps,
        bool includeLineNumbers,
        CancellationToken cancellationToken,
        bool outline = false,
        bool analyzeTempTables = false)
    {
        // Temp analysis deliberately ignores every definition filter, including outline.
        if (!analyzeTempTables)
            ValidateModuleSelection(outline, keyword, keywords, startLine, endLine, occurrence);

        var module = await reader.ReadModuleAsync(schema, name, cancellationToken);
        if (analyzeTempTables) return AnalyzeModuleTempTables(module);
        return ProjectModuleDefinition(module, keyword, keywords, startLine, endLine, contextLines, beforeLines,
            afterLines, maxMatches, occurrence, collapseOverlaps, includeLineNumbers, outline);
    }

    internal object ProjectModuleDefinition(
        ModuleDefinitionInfo module, string? keyword, string[]? keywords, int? startLine, int? endLine,
        int? contextLines, int? beforeLines, int? afterLines, int? maxMatches, int? occurrence,
        bool collapseOverlaps, bool includeLineNumbers, bool outline)
    {
        if (outline)
        {
            var summary = BuildModuleOutline(module);
            ensureBudget(summary, OutlineBudgetHint);
            return summary;
        }

        var slice = BuildModuleDefinitionSlice(module.Definition, keyword, keywords, startLine, endLine,
            contextLines, beforeLines, afterLines, maxMatches, occurrence, collapseOverlaps, maxRows, includeLineNumbers);
        var result = BuildModuleDefinitionResult(module, slice, keyword, occurrence, collapseOverlaps, includeLineNumbers, maxRows);
        ensureBudget(result, DefinitionBudgetHint);
        return result;
    }

    private static object AnalyzeModuleTempTables(ModuleDefinitionInfo module)
    {
        var analysis = AnalyzeTempTables(module.Definition);

        return new
        {
            schema = module.Schema,
            name = module.Name,
            type = module.Type,
            typeDesc = module.TypeDesc,
            module.ModifyDate,
            lineCount = SplitDefinitionLines(module.Definition).Length,
            tempTableCount = analysis.TempTables.Length,
            analysis.TempTables
        };
    }
}
