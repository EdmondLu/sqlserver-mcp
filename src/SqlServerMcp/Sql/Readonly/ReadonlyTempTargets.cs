using Microsoft.SqlServer.TransactSql.ScriptDom;
using static SqlServerMcp.Sql.ReadonlyTableSources;

namespace SqlServerMcp.Sql;

internal static class ReadonlyTempTargets
{
    public static bool IsTempOrTableVariableTarget(TableReference? target)
    {
        return target switch
        {
            NamedTableReference named => IsTempObject(named.SchemaObject),
            VariableTableReference tableVar => IsLocalTableVariable(tableVar),
            _ => false
        };
    }

    private static bool IsLocalTableVariable(VariableTableReference? tableVar)
    {
        var name = tableVar?.Variable?.Name;
        return name is { Length: > 1 }
               && name[0] == '@'
               && name[1] != '@';
    }

    public static bool IsTempObject(SchemaObjectName? name)
    {
        var identifier = name?.BaseIdentifier?.Value;
        return identifier is { Length: > 1 }
               && identifier[0] == '#'
               && identifier[1] != '#'
               && name!.Identifiers.Count == 1;
    }

    public static bool IsTempWriteTarget(
        TableReference? target,
        FromClause? fromClause,
        WithCtesAndXmlNamespaces? ctes)
    {
        if (target is VariableTableReference varTarget)
        {
            return IsLocalTableVariable(varTarget);
        }

        if (target is not NamedTableReference namedTarget)
        {
            return false;
        }

        if (IsTempObject(namedTarget.SchemaObject))
        {
            return true;
        }

        if (namedTarget.SchemaObject.Identifiers.Count != 1)
        {
            return false;
        }

        var targetName = namedTarget.SchemaObject.BaseIdentifier?.Value;
        if (string.IsNullOrWhiteSpace(targetName))
        {
            return false;
        }

        if (fromClause is null)
            return IsSingleLayerTempCte(targetName, ctes);

        // Bind only to a unique source in this FROM. Falling back to a similarly
        // named CTE can authorize a different target under another collation.
        var matches = fromClause.TableReferences.SelectMany(EnumerateTopLevelTables)
            .Where(source => ExposedName(source) == targetName)
            .ToArray();
        return matches is [var match] && IsTempOrTableVarOrSingleLayerTempCte(match, ctes);
    }

    private static bool IsTempOrTableVarOrSingleLayerTempCte(
        TableReference reference,
        WithCtesAndXmlNamespaces? ctes)
    {
        return reference switch
        {
            NamedTableReference named => IsTempObject(named.SchemaObject)
                || (named.SchemaObject.Identifiers.Count == 1
                    && IsSingleLayerTempCte(named.SchemaObject.BaseIdentifier?.Value, ctes)),
            VariableTableReference tableVar => IsLocalTableVariable(tableVar),
            _ => false
        };
    }

    private static bool IsSingleLayerTempCte(string? cteName, WithCtesAndXmlNamespaces? ctes)
    {
        if (string.IsNullOrWhiteSpace(cteName) || ctes?.CommonTableExpressions is null)
        {
            return false;
        }

        var matches = ctes.CommonTableExpressions
            .Where(cte => string.Equals(cte.ExpressionName?.Value, cteName, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length != 1)
        {
            return false;
        }

        if (matches[0].QueryExpression is not QuerySpecification querySpec
            || querySpec.FromClause is null
            || querySpec.FromClause.TableReferences.Count != 1)
        {
            return false;
        }

        return IsTempOrTableVariableTarget(querySpec.FromClause.TableReferences[0]);
    }
}
