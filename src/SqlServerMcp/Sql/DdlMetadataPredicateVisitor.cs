using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal sealed class DdlMetadataPredicateVisitor : TSqlFragmentVisitor
{
    private static readonly HashSet<string> AllowedMetadataPredicateTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "sysobjects",
        "systypes",
        "syscolumns",
        "sysindexes",
        "syscomments"
    };

    private static readonly HashSet<string> AllowedMetadataFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "OBJECT_ID",
        "TYPE_ID",
        "SCHEMA_ID",
        "DATABASE_PRINCIPAL_ID",
        "COL_LENGTH",
        "COLUMNPROPERTY",
        "OBJECTPROPERTY",
        "OBJECTPROPERTYEX",
        "TYPEPROPERTY",
        "INDEXPROPERTY",
        "SERVERPROPERTY",
        "DATABASEPROPERTYEX",
        "ISNULL",
        "COALESCE",
        "NULLIF",
        "LEN",
        "DATALENGTH",
        "UPPER",
        "LOWER",
        "LTRIM",
        "RTRIM",
        "TRIM",
        "LEFT",
        "RIGHT",
        "SUBSTRING",
        "CHARINDEX",
        "COUNT",
        "COUNT_BIG",
        "MAX",
        "MIN",
        "CAST",
        "CONVERT",
        "TRY_CAST",
        "TRY_CONVERT",
        "IIF"
    };

    public List<DdlRejection> Rejections { get; } = [];

    public override void ExplicitVisit(NamedTableReference node)
    {
        var obj = node.SchemaObject;
        if (obj.ServerIdentifier is not null || obj.DatabaseIdentifier is not null)
        {
            Rejections.Add(new DdlRejection(
                node.StartLine,
                node.StartColumn,
                "Cross-database table references are not allowed inside top-level IF guard predicates."));
            return;
        }

        var schema = obj.SchemaIdentifier?.Value;
        var baseName = obj.BaseIdentifier?.Value ?? string.Empty;
        var isSystemCatalog = (!string.IsNullOrWhiteSpace(schema)
                               && (schema.Equals("sys", StringComparison.OrdinalIgnoreCase)
                                   || schema.Equals("INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase)))
                              || (string.IsNullOrWhiteSpace(schema)
                                  && AllowedMetadataPredicateTables.Contains(baseName));
        if (!isSystemCatalog)
        {
            Rejections.Add(new DdlRejection(
                node.StartLine,
                node.StartColumn,
                $"Top-level IF predicate may query only sys.* or INFORMATION_SCHEMA.* metadata views, not '{obj.BaseIdentifier?.Value}'."));
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(SchemaObjectFunctionTableReference node)
    {
        var schema = node.SchemaObject.SchemaIdentifier?.Value;
        if (node.SchemaObject.ServerIdentifier is not null
            || node.SchemaObject.DatabaseIdentifier is not null
            || !string.Equals(schema, "sys", StringComparison.OrdinalIgnoreCase))
        {
            Rejections.Add(new DdlRejection(
                node.StartLine,
                node.StartColumn,
                "User-defined table-valued functions are not allowed inside top-level IF guard predicates."));
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(FunctionCall node)
    {
        var fnName = node.FunctionName?.Value ?? string.Empty;
        var parameters = node.Parameters;
        if (node.CallTarget is MultiPartIdentifierCallTarget multiPart)
        {
            var identifiers = multiPart.MultiPartIdentifier?.Identifiers;
            if (identifiers is null || identifiers.Count != 1 || !identifiers[0].Value.Equals("sys", StringComparison.OrdinalIgnoreCase))
            {
                Rejections.Add(new DdlRejection(
                    node.StartLine,
                    node.StartColumn,
                    $"User-defined scalar function call '{fnName}' is not allowed inside top-level IF guard predicates."));
            }
        }
        else if (node.CallTarget is not null)
        {
            Rejections.Add(new DdlRejection(
                node.StartLine,
                node.StartColumn,
                "Expression call targets are not allowed inside top-level IF guard predicates."));
        }
        else if (!AllowedMetadataFunctions.Contains(fnName))
        {
            Rejections.Add(new DdlRejection(
                node.StartLine,
                node.StartColumn,
                $"Function '{fnName}' is not allowed inside top-level IF guard predicates."));
        }
        else if ((fnName.Equals("OBJECT_ID", StringComparison.OrdinalIgnoreCase)
                  || fnName.Equals("TYPE_ID", StringComparison.OrdinalIgnoreCase))
                 && parameters is { Count: > 0 }
                 && parameters[0] is StringLiteral targetLiteral)
        {
            var text = targetLiteral.Value.Trim();
            var parts = text.Split('.', StringSplitOptions.TrimEntries);
            if (parts.Length >= 3 || text.Contains("..", StringComparison.Ordinal))
            {
                Rejections.Add(new DdlRejection(
                    targetLiteral.StartLine,
                    targetLiteral.StartColumn,
                    $"Cross-database metadata lookup '{text}' is not allowed inside top-level IF guard predicates."));
            }
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(OpenQueryTableReference node)
    {
        Rejections.Add(new DdlRejection(node.StartLine, node.StartColumn, "OPENQUERY is not allowed in top-level IF predicates."));
    }

    public override void ExplicitVisit(OpenRowsetTableReference node)
    {
        Rejections.Add(new DdlRejection(node.StartLine, node.StartColumn, "OPENROWSET is not allowed in top-level IF predicates."));
    }

    public override void ExplicitVisit(BulkOpenRowset node)
    {
        Rejections.Add(new DdlRejection(node.StartLine, node.StartColumn, "OPENROWSET(BULK) is not allowed in top-level IF predicates."));
    }

    public override void ExplicitVisit(AdHocTableReference node)
    {
        Rejections.Add(new DdlRejection(node.StartLine, node.StartColumn, "OPENDATASOURCE is not allowed in top-level IF predicates."));
    }

    public override void ExplicitVisit(NextValueForExpression node)
    {
        Rejections.Add(new DdlRejection(node.StartLine, node.StartColumn, "NEXT VALUE FOR is not allowed in top-level IF predicates."));
    }
}
