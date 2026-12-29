using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal static class ReadonlyTableSources
{
    public static IEnumerable<TableReferenceWithAlias> EnumerateTopLevelTables(TableReference source) => source switch
    {
        JoinTableReference join => EnumerateTopLevelTables(join.FirstTableReference)
            .Concat(EnumerateTopLevelTables(join.SecondTableReference)),
        JoinParenthesisTableReference group => EnumerateTopLevelTables(group.Join),
        TableReferenceWithAlias table => [table],
        _ => []
    };

    public static string? ExposedName(TableReferenceWithAlias source) =>
        source.Alias?.Value ?? (source as NamedTableReference)?.SchemaObject.BaseIdentifier?.Value;
}
