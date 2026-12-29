using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal static class TsqlScriptAnalyzer
{
    private static readonly Regex CreateOrAlterModuleRegex = new(
        @"\bCREATE\s+OR\s+ALTER\s+(?:PROC(?:EDURE)?|FUNCTION|VIEW|TRIGGER)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex CreateModuleRegex = new(
        @"\bCREATE\s+(?:PROC(?:EDURE)?|FUNCTION|VIEW|TRIGGER)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static TsqlScriptAnalysis Analyze(string script)
    {
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(script), out var parseErrors);
        // Module definitions occupy their own batch. Only session temp tables survive GO.
        var batches = new List<TsqlBatchVisitor>();
        var sessionTempTables = new TsqlTempTableScope();
        if (fragment is TSqlScript parsed)
        {
            foreach (var batch in parsed.Batches)
            {
                var visitor = new TsqlBatchVisitor(sessionTempTables);
                batch.Accept(visitor);
                batches.Add(visitor);
            }
        }

        var modules = batches
            .Where(batch => batch.Module is not null)
            .Select(batch => new TsqlModuleAnalysis(batch.Module!, batch.Symbols.Parameters.ToArray()))
            .ToArray();
        var columnReferences = batches.SelectMany(batch => batch.ResolveColumnReferences()).ToArray();
        var diagnostics = parseErrors
            .Select(error => new TsqlValidationDiagnostic(
                "syntax_error",
                "error",
                error.Message,
                error.Line,
                error.Column,
                null,
                null))
            .ToList();

        diagnostics.AddRange(TsqlBatchSymbols.FindDuplicateParameters(modules));
        diagnostics.AddRange(batches.SelectMany(batch => batch.Symbols.FindUndeclaredVariables()));
        diagnostics.AddRange(batches.SelectMany(batch => batch.Inserts.FindMismatches()));
        diagnostics.AddRange(TsqlColumnDiagnostics.FindLocalTableColumnErrors(columnReferences));
        diagnostics.AddRange(TsqlColumnDiagnostics.FindInconclusiveColumnWarnings(columnReferences));
        diagnostics.AddRange(TsqlCatchAnalysis.FindDoomedTransactionCatchWrites(fragment));

        var externalTempTables = batches
            .SelectMany(batch => batch.TempTableReferences.Where(reference => !batch.TempTables.Contains(reference.Name)))
            .GroupBy(reference => reference.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(reference => reference.Line).ThenBy(reference => reference.Column).First())
            .OrderBy(reference => reference.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        diagnostics.AddRange(externalTempTables.Select(reference => new TsqlValidationDiagnostic(
            "external_temp_table",
            "warning",
            $"Temporary table '{reference.Name}' is referenced but not created by this script; it is treated as a caller-provided contract.",
            reference.Line,
            reference.Column,
            reference.Name,
            "Verify that every caller creates the temporary table with the required columns before invoking this module.")));

        var hasCreateOrAlter = modules.Length > 1
            ? batches.Where(batch => batch.Module is not null).All(batch => batch.HasCreateOrAlter)
            : CreateOrAlterModuleRegex.IsMatch(script);
        var hasCreateModule = CreateModuleRegex.IsMatch(script);
        if (hasCreateModule && !hasCreateOrAlter)
        {
            diagnostics.Add(new TsqlValidationDiagnostic(
                "create_or_alter_recommended",
                "warning",
                "Module script uses CREATE without OR ALTER.",
                1,
                1,
                null,
                "Use CREATE OR ALTER for idempotent deployment."));
        }

        if (batches.FirstOrDefault(batch => batch.HasDynamicSql) is { } dynamicBatch)
        {
            diagnostics.Add(new TsqlValidationDiagnostic(
                "dynamic_sql_unverified",
                "warning",
                "Dynamic SQL was detected and cannot be fully resolved by static validation.",
                dynamicBatch.DynamicSqlLine,
                dynamicBatch.DynamicSqlColumn,
                null,
                "Review generated SQL separately or validate a concrete expanded statement."));
        }

        return new TsqlScriptAnalysis(
            parseErrors.Count == 0,
            hasCreateOrAlter,
            modules,
            batches.SelectMany(batch => batch.ObjectReferences)
                .GroupBy(reference => new
                {
                    reference.Schema,
                    reference.Name,
                    reference.Kind,
                    reference.Line,
                    reference.Column
                })
                .Select(group => group.First())
                .ToArray(),
            columnReferences,
            batches.SelectMany(batch => batch.Symbols.UserTypes)
                .GroupBy(type => new { type.Schema, type.Name, type.Line, type.Column })
                .Select(group => group.First())
                .ToArray(),
            batches.Select(batch => batch.TempTables).Distinct().SelectMany(scope => scope.Tables)
                .OrderBy(table => table.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            externalTempTables,
            batches.SelectMany(batch => batch.Symbols.TableVariables.Values)
                .OrderBy(table => table.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            batches.SelectMany(batch => batch.Queries.CteNames)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            diagnostics
                .OrderBy(diagnostic => diagnostic.Line ?? int.MaxValue)
                .ThenBy(diagnostic => diagnostic.Column ?? int.MaxValue)
                .ThenBy(diagnostic => diagnostic.Category, StringComparer.OrdinalIgnoreCase)
                .ToArray());
    }
}
