using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

// One scope is shared across session batches. Each module gets a separate scope.
internal sealed class TsqlTempTableScope
{
    private readonly Dictionary<string, TsqlTempTable> _tables = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<TsqlTempTable> Tables => _tables.Values;

    public bool Contains(string name) => _tables.ContainsKey(name);

    public void Declare(CreateTableStatement node)
    {
        var objectName = TsqlBatchSymbols.ReadObjectName(node.SchemaObjectName);
        if (objectName.Name.StartsWith('#'))
        {
            var columns = node.Definition.ColumnDefinitions
                .Select(column => column.ColumnIdentifier.Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _tables[objectName.Name] = new TsqlTempTable(
                objectName.Name,
                node.StartLine,
                node.StartColumn,
                columns);
        }
    }

    public TsqlColumnBinding Bind(string name)
    {
        if (_tables.TryGetValue(name, out var tempTable))
        {
            return new TsqlColumnBinding(
                "temporary_table",
                null,
                tempTable.Name,
                tempTable.Columns);
        }

        return new TsqlColumnBinding(
            "external_temp_table_contract",
            null,
            name,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }
}
