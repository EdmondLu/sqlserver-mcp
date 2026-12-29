namespace SqlServerMcp.Sql;

// Resolve only after all batches have been visited so the final session temp definitions are visible.
internal sealed class TsqlColumnResolver(
    TsqlQueryScopes queries,
    TsqlTempTableScope tempTables,
    IReadOnlyDictionary<string, TsqlTableVariable> tableVariables)
{
    public TsqlColumnReference[] ResolveColumnReferences()
    {
        var sourcesByScope = queries.TableSources
            .Select(source => new
            {
                Source = source,
                Scope = FindInnermostScope(source.StartOffset)
            })
            .Where(item => item.Scope is not null)
            .GroupBy(item => item.Scope!.StartOffset)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => item.Source).ToArray());

        return queries.ColumnReferences
            .Select(reference => ResolveColumnReference(reference, sourcesByScope))
            .ToArray();
    }

    private TsqlColumnReference ResolveColumnReference(
        TsqlRawColumnReference reference,
        IReadOnlyDictionary<int, TsqlTableSource[]> sourcesByScope)
    {
        if (reference.Identifiers.Length < 2)
        {
            return new TsqlColumnReference(
                reference.Identifiers,
                reference.Line,
                reference.Column,
                null,
                null,
                null);
        }

        var qualifier = reference.Identifiers[^2];
        var containingScopes = queries.Scopes
            .Where(scope => scope.Contains(reference.StartOffset))
            .OrderBy(scope => scope.Length)
            .ToArray();
        foreach (var scope in containingScopes)
        {
            if (!sourcesByScope.TryGetValue(scope.StartOffset, out var sources))
            {
                continue;
            }

            var matches = sources
                .Where(source => source.Qualifier.Equals(qualifier, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matches.Length == 0)
            {
                continue;
            }

            if (matches.Length > 1)
            {
                return new TsqlColumnReference(
                    reference.Identifiers,
                    reference.Line,
                    reference.Column,
                    null,
                    $"Alias '{qualifier}' has multiple possible sources in the same query scope.",
                    scope.StartOffset);
            }

            var source = matches[0];
            var binding = BuildColumnBinding(source);
            return binding is not null
                ? new TsqlColumnReference(
                    reference.Identifiers,
                    reference.Line,
                    reference.Column,
                    binding,
                    null,
                    scope.StartOffset)
                : new TsqlColumnReference(
                    reference.Identifiers,
                    reference.Line,
                    reference.Column,
                    null,
                    $"Alias '{qualifier}' refers to a derived, CTE, or otherwise statically unresolved row source.",
                    scope.StartOffset);
        }

        return new TsqlColumnReference(
            reference.Identifiers,
            reference.Line,
            reference.Column,
            null,
            null,
            containingScopes.FirstOrDefault()?.StartOffset);
    }

    private TsqlColumnBinding? BuildColumnBinding(TsqlTableSource source)
    {
        var cteProjection = queries.CteProjections
            .Where(candidate => candidate.Name.Equals(source.ObjectName, StringComparison.OrdinalIgnoreCase)
                                && candidate.StartOffset <= source.StartOffset)
            .OrderByDescending(candidate => candidate.StartOffset)
            .Select(candidate => candidate.Projection)
            .FirstOrDefault();
        if (cteProjection is not null)
        {
            return cteProjection.Complete
                ? new TsqlColumnBinding(
                    "cte",
                    null,
                    source.ObjectName,
                    cteProjection.Columns)
                : null;
        }

        if (source.ObjectName.StartsWith('#'))
        {
            return tempTables.Bind(source.ObjectName);
        }

        if (source.ObjectName.StartsWith('@')
            && tableVariables.TryGetValue(source.ObjectName, out var tableVariable))
        {
            return new TsqlColumnBinding(
                "table_variable",
                null,
                tableVariable.Name,
                tableVariable.Columns);
        }

        if (source.SourceKind is "cte" or "derived_table")
        {
            return source.ProjectionComplete
                ? new TsqlColumnBinding(
                    source.SourceKind,
                    null,
                    source.ObjectName,
                    source.Columns ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase))
                : null;
        }

        if (queries.CteNames.Contains(source.ObjectName) || source.Reference is null)
        {
            return null;
        }

        return new TsqlColumnBinding(
            "database_object",
            source.Reference.Schema,
            source.Reference.Name,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    private TsqlQueryScope? FindInnermostScope(int offset)
    {
        return queries.Scopes
            .Where(scope => scope.Contains(offset))
            .OrderBy(scope => scope.Length)
            .FirstOrDefault();
    }
}
