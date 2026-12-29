using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal static class TableScriptAnalyzer
{
    public static TableScriptAnalysis Analyze(string script, string schema, string name,
        Action<SchemaObjectName, string?>? validateScope = null)
    {
        using var reader = new StringReader(script);
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(reader, out var parseErrors);
        var diagnostics = parseErrors
            .Select(error => new TableScriptDiagnostic(
                "syntax_error",
                "error",
                error.Message,
                error.Line,
                error.Column))
            .ToList();
        if (parseErrors.Count > 0)
        {
            return new TableScriptAnalysis(false, null, diagnostics.ToArray());
        }

        var collector = new TableStatementCollector();
        fragment.Accept(collector);
        void CheckScope(SchemaObjectName target)
        {
            if (validateScope is null) return;
            var database = target.DatabaseIdentifier?.Value ??
                collector.CatalogChanges.FindLast(change => change.StartOffset < target.StartOffset)?.DatabaseName.Value;
            validateScope(target, database);
        }

        var matchingCreates = collector.CreateTables
            .Where(statement => IsTarget(statement.SchemaObjectName, schema, name))
            .OrderBy(statement => statement.StartOffset)
            .ToArray();
        if (matchingCreates.Length == 0)
        {
            diagnostics.Add(new TableScriptDiagnostic(
                "create_table_missing",
                "error",
                $"No CREATE TABLE statement for '{schema}.{name}' was found.",
                null,
                null));
            return new TableScriptAnalysis(true, null, diagnostics.ToArray());
        }

        if (matchingCreates.Length > 1)
        {
            diagnostics.Add(new TableScriptDiagnostic(
                "multiple_create_table_statements",
                "error",
                $"Multiple CREATE TABLE statements for '{schema}.{name}' were found.",
                matchingCreates[1].StartLine,
                matchingCreates[1].StartColumn));
            return new TableScriptAnalysis(true, null, diagnostics.ToArray());
        }

        var create = matchingCreates[0];
        CheckScope(create.SchemaObjectName);
        var builder = new TableSchemaBuilder(schema, name);
        builder.ApplyDefinition(create.Definition, script, diagnostics);
        var laterStatements = collector.Operations
            .Where(operation => operation.Fragment.StartOffset > create.StartOffset)
            .Where(operation => operation.Target is not null && IsTarget(operation.Target, schema, name))
            .OrderBy(operation => operation.Fragment.StartOffset)
            .ToArray();
        foreach (var operation in laterStatements)
        {
            CheckScope(operation.Target!);
            switch (operation.Fragment)
            {
                case AlterTableAddTableElementStatement add:
                    builder.ApplyDefinition(add.Definition, script, diagnostics);
                    break;
                case AlterTableAlterColumnStatement alter:
                    builder.AlterColumn(alter, script, diagnostics);
                    break;
                case AlterTableDropTableElementStatement drop:
                    builder.DropElements(drop, diagnostics);
                    break;
                case CreateIndexStatement createIndex:
                    builder.AddIndex(createIndex, script, diagnostics);
                    break;
                case DropIndexClause dropIndex:
                    builder.DropIndex(dropIndex.Index.Value);
                    break;
            }
        }

        foreach (var execute in collector.ExecuteStatements.OrderBy(statement => statement.StartOffset))
        {
            builder.ApplyDescription(execute, diagnostics, CheckScope);
        }

        return new TableScriptAnalysis(
            true,
            builder.Build(),
            diagnostics
                .OrderBy(diagnostic => diagnostic.Line ?? int.MaxValue)
                .ThenBy(diagnostic => diagnostic.Column ?? int.MaxValue)
                .ToArray());
    }

    public static TableStructureComparison Compare(
        TableSchemaModel expected,
        TableSchemaModel actual,
        bool includeDescriptions = false)
        => TableSchemaComparer.Compare(expected, actual, includeDescriptions);

    public static string BuildDatabaseTypeSignature(
        string typeSchema,
        string typeName,
        bool isUserDefined,
        int maxLengthBytes,
        byte precision,
        byte scale)
        => TableSchemaNormalization.BuildDatabaseTypeSignature(
            typeSchema, typeName, isUserDefined, maxLengthBytes, precision, scale);

    public static string NormalizeExpression(string? value)
        => TableSchemaNormalization.NormalizeExpression(value);

    private static bool IsTarget(SchemaObjectName? objectName, string schema, string name)
    {
        return objectName is not null
               && (objectName.SchemaIdentifier?.Value ?? "dbo").Equals(schema, StringComparison.OrdinalIgnoreCase)
               && (objectName.BaseIdentifier?.Value ?? string.Empty).Equals(name, StringComparison.OrdinalIgnoreCase);
    }
}
