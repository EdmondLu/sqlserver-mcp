using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{
    public Task<object> CompareModulesAsync(string schema, string name, string otherSchema, string otherName,
        bool ignoreDeclaredName, string? diffMode, int? maxHunks, int? maxDiffLinesPerSide, CancellationToken cancellationToken,
        string? database = null, string? otherDatabase = null, SqlMetadataService? comparisonSource = null)
        => CompareModulesCoreAsync(schema, name, otherSchema, otherName, ignoreDeclaredName, diffMode,
            maxHunks, maxDiffLinesPerSide, cancellationToken, database, otherDatabase, comparisonSource ?? this,
            static (source, s, n, ct) => source.GetModuleDefinitionCoreAsync(s, n, ct));

    internal async Task<object> CompareModulesCoreAsync(string schema, string name, string otherSchema, string otherName,
        bool ignoreDeclaredName, string? diffMode, int? maxHunks, int? maxDiffLinesPerSide, CancellationToken cancellationToken,
        string? database, string? otherDatabase, SqlMetadataService rightSource,
        Func<SqlMetadataService, string, string, CancellationToken, Task<ModuleDefinitionInfo>> readModule)
    {
        var (leftDb, leftSchema, leftName) = _options.ResolveQualifiedObject(
            database,
            schema,
            name,
            "dbo",
            _connectionFactory.CurrentDatabase);
        var (rightDb, rightSchema, rightName) = rightSource._options.ResolveQualifiedObject(
            otherDatabase,
            otherSchema,
            otherName,
            "dbo",
            leftDb);
        ValidateMetadataIdentifier(leftSchema, nameof(schema));
        ValidateMetadataIdentifier(leftName, nameof(name));
        ValidateMetadataIdentifier(rightSchema, nameof(otherSchema));
        ValidateMetadataIdentifier(rightName, nameof(otherName));
        var diffOptions = BuildDiffOutputOptions(3, diffMode, maxHunks, maxDiffLinesPerSide);
        ModuleDefinitionInfo left;
        using (_connectionFactory.UseDatabase(leftDb))
        {
            left = await readModule(this, leftSchema, leftName, cancellationToken);
        }

        ModuleDefinitionInfo right;
        if (ReferenceEquals(this, rightSource) && leftDb.Equals(rightDb, StringComparison.OrdinalIgnoreCase)
            && leftSchema.Equals(rightSchema, StringComparison.OrdinalIgnoreCase)
            && leftName.Equals(rightName, StringComparison.OrdinalIgnoreCase))
        {
            right = left;
        }
        else
        {
            using (rightSource._connectionFactory.UseDatabase(rightDb))
            {
                right = await readModule(rightSource, rightSchema, rightName, cancellationToken);
            }
        }

        if (left.Definition.Length > MaxCompareFileBytes / 2 || right.Definition.Length > MaxCompareFileBytes / 2)
        {
            throw new SqlMcpException(ErrorCodes.ResultTooLarge, "Module definition exceeds the comparison size limit.");
        }

        var match = CompareModuleDefinitionTexts(left.Definition, right.Definition, ignoreDeclaredName);
        // Diff the original source so reported line numbers remain valid even for multiline identifiers.
        var diff = BuildLineDiff(left.Definition, right.Definition, diffOptions);
        var result = new
        {
            left = new { server = _options.Server, database = leftDb, databaseRoute = _options.DatabaseRoute(leftDb), left.Schema, left.Name, left.Type, left.ModifyDate, sha256 = ComputeSha256Hex(left.Definition) },
            right = new { server = rightSource._options.Server, database = rightDb, databaseRoute = rightSource._options.DatabaseRoute(rightDb), right.Schema, right.Name, right.Type, right.ModifyDate, sha256 = ComputeSha256Hex(right.Definition) },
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
        EnsureQueryResultBudget(result);
        return result;
    }

    internal static ModuleTextMatch CompareModuleDefinitionTexts(string left, string right, bool ignoreDeclaredName)
    {
        var normalizedLeft = ignoreDeclaredName ? ReplaceDeclaredModuleName(left) : left;
        var normalizedRight = ignoreDeclaredName ? ReplaceDeclaredModuleName(right) : right;
        return new ModuleTextMatch(
            string.Equals(left, right, StringComparison.Ordinal),
            string.Equals(NormalizeSqlModuleTextForComparison(normalizedLeft), NormalizeSqlModuleTextForComparison(normalizedRight), StringComparison.Ordinal),
            string.Equals(NormalizeSqlModuleTokens(normalizedLeft, false), NormalizeSqlModuleTokens(normalizedRight, false), StringComparison.Ordinal),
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
