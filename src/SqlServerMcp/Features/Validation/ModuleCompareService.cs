using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using ModuleDefinitionInfo = SqlServerMcp.Sql.SqlMetadataService.ModuleDefinitionInfo;

namespace SqlServerMcp.Features.Validation;

internal static class ModuleCompareService
{
    // Both targets are authorized by the caller under the same request lease.
    internal static async Task<object> CompareAsync(IModuleComparisonSource left, IModuleComparisonSource right,
        string schema, string name, string otherSchema, string otherName,
        bool ignoreDeclaredName, string? diffMode, int? maxHunks, int? maxDiffLinesPerSide,
        CancellationToken cancellationToken)
    {
        // Qualifiers must agree with each bound catalog. Finish both preflights before the first read.
        var leftObject = left.ResolveObject(schema, name);
        var rightObject = right.ResolveObject(otherSchema, otherName);
        MetadataIdentifier.Validate(leftObject.Schema, nameof(schema));
        MetadataIdentifier.Validate(leftObject.Name, nameof(name));
        MetadataIdentifier.Validate(rightObject.Schema, nameof(otherSchema));
        MetadataIdentifier.Validate(rightObject.Name, nameof(otherName));
        var diffOptions = SqlMetadataService.BuildDiffOutputOptions(3, diffMode, maxHunks, maxDiffLinesPerSide);

        var leftModule = await left.ReadModuleAsync(leftObject.Schema, leftObject.Name, cancellationToken);
        // Preserve compare_modules' case-insensitive reuse, distinct from batch metadata reads.
        var reuse = left.IsSameTarget(right)
            && leftObject.Database.Equals(rightObject.Database, StringComparison.OrdinalIgnoreCase)
            && leftObject.Schema.Equals(rightObject.Schema, StringComparison.OrdinalIgnoreCase)
            && leftObject.Name.Equals(rightObject.Name, StringComparison.OrdinalIgnoreCase);
        var rightModule = reuse
            ? leftModule
            : await right.ReadModuleAsync(rightObject.Schema, rightObject.Name, cancellationToken);

        if (leftModule.Definition.Length > SqlMetadataService.MaxCompareFileBytes / 2
            || rightModule.Definition.Length > SqlMetadataService.MaxCompareFileBytes / 2)
        {
            throw new SqlMcpException(ErrorCodes.ResultTooLarge, "Module definition exceeds the comparison size limit.");
        }

        var match = CompareModuleDefinitionTexts(leftModule.Definition, rightModule.Definition, ignoreDeclaredName);
        // Diff the original source so reported line numbers remain valid even for multiline identifiers.
        var diff = SqlMetadataService.BuildLineDiff(leftModule.Definition, rightModule.Definition, diffOptions);
        var result = new
        {
            left = Describe(left, leftObject.Database, leftModule),
            right = Describe(right, rightObject.Database, rightModule),
            comparison = match,
            diff = new
            {
                diff.Mode,
                diff.Truncated,
                diff.TotalHunkCount,
                diff.ReturnedHunkCount,
                diff.OmittedHunkCount,
                leftChangedLineCount = diff.DatabaseChangedLineCount,
                rightChangedLineCount = diff.FileChangedLineCount,
                hunks = diff.Hunks.Select(hunk => new
                {
                    leftStartLine = hunk.DatabaseStartLine,
                    leftEndLine = hunk.DatabaseEndLine,
                    rightStartLine = hunk.FileStartLine,
                    rightEndLine = hunk.FileEndLine,
                    leftLinesTruncated = hunk.DatabaseLinesTruncated,
                    rightLinesTruncated = hunk.FileLinesTruncated,
                    leftLines = hunk.DatabaseLines,
                    rightLines = hunk.FileLines
                }).ToArray()
            },
            note = "Source comparison only; no temporary files or target execution. Definitions are read sequentially, not as an atomic snapshot. Token matches do not prove runtime equivalence or deployment history. Diff lines always refer to original definitions, including declared names."
        };
        left.EnsureResultBudget(result);
        return result;
    }

    private static object Describe(IModuleComparisonSource source, string database, ModuleDefinitionInfo module) => new
    {
        connection = source.ConnectionName,
        server = source.Server,
        database,
        module.Schema,
        module.Name,
        module.Type,
        module.ModifyDate,
        sha256 = SqlMetadataService.ComputeSha256Hex(module.Definition)
    };

    internal static ModuleTextMatch CompareModuleDefinitionTexts(string left, string right, bool ignoreDeclaredName)
    {
        var normalizedLeft = ignoreDeclaredName ? ReplaceDeclaredModuleName(left) : left;
        var normalizedRight = ignoreDeclaredName ? ReplaceDeclaredModuleName(right) : right;
        return new ModuleTextMatch(
            string.Equals(left, right, StringComparison.Ordinal),
            string.Equals(SqlMetadataService.NormalizeSqlModuleTextForComparison(normalizedLeft),
                SqlMetadataService.NormalizeSqlModuleTextForComparison(normalizedRight), StringComparison.Ordinal),
            string.Equals(SqlMetadataService.NormalizeSqlModuleTokens(normalizedLeft, false),
                SqlMetadataService.NormalizeSqlModuleTokens(normalizedRight, false), StringComparison.Ordinal),
            ignoreDeclaredName);
    }

    private static string ReplaceDeclaredModuleName(string definition)
    {
        var parser = new TSql180Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(definition), out var errors);
        if (errors.Count > 0 || fragment is not TSqlScript script || script.Batches.Count != 1
            || script.Batches[0].Statements.Count != 1)
        {
            throw new SqlMcpException(ErrorCodes.SqlParseFailed,
                "Cannot safely identify one module declaration for name-independent comparison.",
                hint: "Use ignoreDeclaredName=false to compare original definitions without rewriting declaration names.");
        }
        SchemaObjectName? declaredName = script.Batches[0].Statements[0] switch
        {
            CreateProcedureStatement node => node.ProcedureReference.Name,
            AlterProcedureStatement node => node.ProcedureReference.Name,
            CreateOrAlterProcedureStatement node => node.ProcedureReference.Name,
            CreateFunctionStatement node => node.Name,
            AlterFunctionStatement node => node.Name,
            CreateOrAlterFunctionStatement node => node.Name,
            CreateViewStatement node => node.SchemaObjectName,
            AlterViewStatement node => node.SchemaObjectName,
            CreateOrAlterViewStatement node => node.SchemaObjectName,
            CreateTriggerStatement node => node.Name,
            AlterTriggerStatement node => node.Name,
            CreateOrAlterTriggerStatement node => node.Name,
            _ => null
        };
        if (declaredName is null)
        {
            throw new SqlMcpException(ErrorCodes.SqlParseFailed, "No supported module declaration was found.");
        }
        return string.Concat(definition.AsSpan(0, declaredName.StartOffset), "[__mcp_compared_module__]",
            definition.AsSpan(declaredName.StartOffset + declaredName.FragmentLength));
    }

    internal sealed record ModuleTextMatch(bool ExactMatch, bool NormalizedTextMatch, bool TokenMatch, bool DeclaredNameIgnored);
}
