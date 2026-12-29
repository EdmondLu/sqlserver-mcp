using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Features.Validation;

internal static class LocalCompareService
{
    internal static async Task<object> CompareFileAsync(
        ILocalComparisonSource source, string schema, string name, string filePath, string kind,
        int? contextLines, string? diffMode, int? maxHunks, int? maxDiffLinesPerSide,
        bool includeDetails, bool includeDescriptions, int? maxTotalTokens, string[]? fields,
        CancellationToken cancellationToken)
    {
        if (kind == "module")
        {
            var options = SqlMetadataService.BuildDiffOutputOptions(contextLines, diffMode, maxHunks, maxDiffLinesPerSide);
            return await CompareModuleAsync(source.Database, schema, name, filePath, options,
                source.ReadModuleAsync, cancellationToken);
        }

        if (kind != "table")
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Use kind=module or kind=table with filePath.");

        return await CompareTableAsync(source, schema, name, filePath, includeDetails, includeDescriptions,
            maxTotalTokens, fields, cancellationToken);
    }

    internal static async Task<object> CompareTableAsync(
        ILocalComparisonSource source, string schema, string name, string filePath,
        bool includeDetails, bool includeDescriptions, int? maxTotalTokens, string[]? fields,
        CancellationToken cancellationToken)
    {
        var (file, script) = await ReadCheckedFileAsync(source.Database, schema, name, filePath, "table", cancellationToken);
        var analysis = TableScriptAnalyzer.Analyze(script, schema, name, (target, database) =>
        {
            if (target.ServerIdentifier is not null || (!string.IsNullOrEmpty(database)
                && !source.Database.Equals(database, StringComparison.OrdinalIgnoreCase)))
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, "target_conflict: Table operation uses another catalog.",
                    $"Expected '{source.Database}.{schema}.{name}'. Check the statement at line {target.StartLine}.",
                    "Check USE and explicit database qualifiers in the local file.");
        });
        cancellationToken.ThrowIfCancellationRequested();
        var actual = analysis.Table is null ? null : await source.TryReadTableAsync(schema, name, cancellationToken);
        return SqlMetadataService.BuildTableComparisonResult(schema, name, file, analysis, actual,
            includeDetails, includeDescriptions, maxTotalTokens, fields);
    }

    internal static async Task<SqlMetadataService.ModuleFileComparisonResult> CompareModuleAsync(
        string database, string schema, string name, string filePath, SqlMetadataService.DiffOutputOptions options,
        Func<string, string, CancellationToken, Task<SqlMetadataService.ModuleDefinitionInfo>> readModule,
        CancellationToken cancellationToken)
    {
        var (file, script) = await ReadCheckedFileAsync(database, schema, name, filePath, "module", cancellationToken);
        var module = await readModule(schema, name, cancellationToken);
        return SqlMetadataService.BuildModuleFileComparison(module, file, script, options);
    }

    internal static async Task<(FileInfo File, string Text)> ReadCheckedFileAsync(
        string database, string schema, string name, string filePath, string kind, CancellationToken cancellationToken)
    {
        var (file, script) = await SqlFileTextDecoder.ReadCompareFileAsync(filePath, cancellationToken);
        ValidateDeclaration(script, database, schema, name, kind);
        cancellationToken.ThrowIfCancellationRequested();
        return (file, script);
    }

    internal static void ValidateDeclaration(string script, string database, string schema, string name, string kind)
    {
        Declaration? otherTable = null;
        var found = false;
        foreach (var declaration in ReadDeclarations(script))
        {
            var sameObject = kind == declaration.Kind && name.Equals(declaration.Name, StringComparison.OrdinalIgnoreCase)
                && !Conflicts(declaration.Schema, schema);
            // TableScriptAnalyzer selects one table from a script that can also define auxiliary tables.
            // Never let it merge changes for the same schema/name in a different catalog.
            if (!sameObject && declaration.Kind == "table")
            {
                otherTable ??= declaration;
                continue;
            }
            if (!sameObject || Conflicts(declaration.Database, database)) throw Conflict(declaration);
            found = true;
        }
        if (!found && otherTable is not null) throw Conflict(otherTable);

        static bool Conflicts(string? declared, string expected) =>
            !string.IsNullOrEmpty(declared) && !expected.Equals(declared, StringComparison.OrdinalIgnoreCase);

        SqlMcpException Conflict(Declaration actual)
        {
            var declared = string.Join(".", new[] { actual.Database, actual.Schema, actual.Name }
                .Where(part => !string.IsNullOrEmpty(part)));
            return new SqlMcpException(ErrorCodes.ConfigInvalid, "target_conflict: Local SQL declaration differs from the requested target.",
                $"Expected {kind} '{database}.{schema}.{name}', found {actual.Kind} '{declared}' at line {actual.Line}.",
                "Check the target and pass the absolute filePath of its SQL file.");
        }
    }

    private sealed record Declaration(string Kind, string? Database, string? Schema, string Name, int Line);

    private static IEnumerable<Declaration> ReadDeclarations(string script)
    {
        // Full module parsing can discard the declaration for unsupported bodies or three-part names.
        // Parse just the named headers. Comments, strings and referenced objects are not declarations.
        var parser = new TSql180Parser(initialQuotedIdentifiers: true);
        var tokens = parser.GetTokenStream(new StringReader(script), out _)
            .Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment
                or TSqlTokenType.MultilineComment))
            .ToArray();
        string? useDatabase = null;
        var inModule = false;
        for (var i = 0; i + 2 < tokens.Length; i++)
        {
            var verb = tokens[i].TokenType;
            if (verb == TSqlTokenType.Go) inModule = false;
            if (inModule) continue;

            if (verb == TSqlTokenType.Use && IsIdentifier(tokens[i + 1])
                && (i == 0 || tokens[i - 1].TokenType is TSqlTokenType.Go or TSqlTokenType.Semicolon
                    || tokens[i + 2].TokenType is TSqlTokenType.Go or TSqlTokenType.Semicolon))
            {
                useDatabase = Identifier.DecodeIdentifier(tokens[i + 1].Text, out _);
                continue;
            }

            // CREATE OR ALTER is covered by the ALTER token.
            if (verb is not (TSqlTokenType.Create or TSqlTokenType.Alter)) continue;
            var declaredKind = tokens[i + 1].TokenType switch
            {
                TSqlTokenType.Proc or TSqlTokenType.Procedure or TSqlTokenType.Function
                    or TSqlTokenType.View or TSqlTokenType.Trigger => "module",
                TSqlTokenType.Table => "table",
                _ => null
            };
            if (declaredKind is null || !IsIdentifier(tokens[i + 2])) continue;

            inModule = declaredKind == "module";
            var start = i + 2;
            var end = start;
            while (end + 1 < tokens.Length && tokens[end + 1].TokenType == TSqlTokenType.Dot)
            {
                end++;
                if (end + 1 < tokens.Length && IsIdentifier(tokens[end + 1])) end++;
            }

            var identifier = script[tokens[start].Offset..(tokens[end].Offset + tokens[end].Text.Length)];
            var target = parser.ParseSchemaObjectName(new StringReader(identifier), out var errors);
            if (errors.Count != 0 || target?.BaseIdentifier is null) continue;

            yield return new Declaration(declaredKind, target.DatabaseIdentifier?.Value ?? useDatabase,
                target.SchemaIdentifier?.Value, target.BaseIdentifier.Value, tokens[i].Line);
        }

        static bool IsIdentifier(TSqlParserToken token) => token.TokenType is TSqlTokenType.Identifier
            or TSqlTokenType.QuotedIdentifier or TSqlTokenType.AsciiStringOrQuotedIdentifier;
    }
}
