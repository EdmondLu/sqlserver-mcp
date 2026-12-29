using System.Data;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Features.Metadata;

internal sealed class TableModelReader(SqlQueryReader sqlReader, ObjectCatalogReader objectReader)
{
    internal async Task<TableSchemaModel?> TryLoadTableSchemaModelAsync(
        string schema, string name, CancellationToken cancellationToken)
    {
        try
        {
            return await LoadTableSchemaModelAsync(schema, name, cancellationToken);
        }
        catch (SqlMcpException ex) when (ex.ErrorCode == ErrorCodes.ObjectNotFound)
        {
            // A missing table is a comparison outcome. Other failures must propagate.
            return null;
        }
    }

    private async Task<TableSchemaModel> LoadTableSchemaModelAsync(
        string schema,
        string name,
        CancellationToken cancellationToken)
    {
        var dbObject = await objectReader.GetObjectAsync(schema, name, ["U"], cancellationToken);
        const string columnSql = """
                                 SELECT
                                     column_id=C.column_id,
                                     column_name=C.name,
                                     type_schema=SCHEMA_NAME(T.schema_id),
                                     type_name=T.name,
                                     is_user_defined=T.is_user_defined,
                                     max_length=C.max_length,
                                     precision=C.precision,
                                     scale=C.scale,
                                     is_nullable=C.is_nullable,
                                     is_identity=CONVERT(bit, CASE WHEN IC.column_id IS NULL THEN 0 ELSE 1 END),
                                     is_computed=C.is_computed,
                                     computed_definition=CC.definition,
                                     default_constraint_name=DC.name,
                                     default_definition=DC.definition,
                                     description=CONVERT(NVARCHAR(4000), EP.value)
                                 FROM sys.columns C
                                 INNER JOIN sys.types T ON T.user_type_id=C.user_type_id
                                 LEFT JOIN sys.identity_columns IC ON IC.object_id=C.object_id AND IC.column_id=C.column_id
                                 LEFT JOIN sys.computed_columns CC ON CC.object_id=C.object_id AND CC.column_id=C.column_id
                                 LEFT JOIN sys.default_constraints DC ON DC.parent_object_id=C.object_id AND DC.parent_column_id=C.column_id
                                 LEFT JOIN sys.extended_properties EP ON EP.class=1
                                     AND EP.major_id=C.object_id
                                     AND EP.minor_id=C.column_id
                                     AND EP.name=N'MS_Description'
                                 WHERE C.object_id=@objectId
                                 ORDER BY C.column_id;
                                 """;
        var columns = await sqlReader.QueryAsync(
            columnSql,
            [new("@objectId", SqlDbType.Int, dbObject.ObjectId)],
            reader => new TableColumnSpec(
                reader.GetInt32("column_id"),
                reader.GetString("column_name"),
                TableScriptAnalyzer.BuildDatabaseTypeSignature(
                    reader.GetString("type_schema"),
                    reader.GetString("type_name"),
                    reader.GetBoolean("is_user_defined"),
                    reader.GetInt16("max_length"),
                    reader.GetByte("precision"),
                    reader.GetByte("scale")),
                reader.GetBoolean("is_nullable"),
                reader.GetBoolean("is_identity"),
                reader.GetBoolean("is_computed"),
                TableScriptAnalyzer.NormalizeExpression(reader.GetNullableString("computed_definition")),
                reader.GetNullableString("default_constraint_name"),
                TableScriptAnalyzer.NormalizeExpression(reader.GetNullableString("default_definition")),
                reader.GetNullableString("description")),
            cancellationToken);

        const string indexSql = """
                                SELECT
                                    index_id=I.index_id,
                                    index_name=I.name,
                                    type_desc=I.type_desc,
                                    is_unique=I.is_unique,
                                    is_primary_key=I.is_primary_key,
                                    filter_definition=I.filter_definition,
                                    key_ordinal=IC.key_ordinal,
                                    index_column_id=IC.index_column_id,
                                    is_included_column=IC.is_included_column,
                                    is_descending_key=IC.is_descending_key,
                                    column_name=C.name
                                FROM sys.indexes I
                                LEFT JOIN sys.index_columns IC ON IC.object_id=I.object_id AND IC.index_id=I.index_id
                                LEFT JOIN sys.columns C ON C.object_id=IC.object_id AND C.column_id=IC.column_id
                                WHERE I.object_id=@objectId AND I.index_id>0 AND I.is_hypothetical=0
                                ORDER BY I.index_id, IC.key_ordinal, IC.index_column_id;
                                """;
        var indexRows = await sqlReader.QueryAsync(
            indexSql,
            [new("@objectId", SqlDbType.Int, dbObject.ObjectId)],
            reader => new IndexRow(
                reader.GetInt32("index_id"),
                reader.GetNullableString("index_name"),
                reader.GetString("type_desc"),
                reader.GetBoolean("is_unique"),
                reader.GetBoolean("is_primary_key"),
                !string.IsNullOrWhiteSpace(reader.GetNullableString("filter_definition")),
                reader.GetNullableString("filter_definition"),
                reader.GetByte("key_ordinal"),
                reader.GetInt32("index_column_id"),
                reader.GetBoolean("is_included_column"),
                reader.GetBoolean("is_descending_key"),
                reader.GetNullableString("column_name")),
            cancellationToken);
        var indexes = indexRows
            .GroupBy(row => row.IndexId)
            .Select(group =>
            {
                var first = group.First();
                return new TableIndexSpec(
                    first.IndexName,
                    first.TypeDesc.StartsWith("CLUSTERED", StringComparison.OrdinalIgnoreCase) ? "CLUSTERED" : "NONCLUSTERED",
                    first.IsUnique,
                    first.IsPrimaryKey,
                    group.Where(row => !row.IsIncludedColumn && row.KeyOrdinal > 0 && row.ColumnName is not null)
                        .OrderBy(row => row.KeyOrdinal)
                        .Select(row => new TableKeyColumnSpec(row.ColumnName!, row.IsDescendingKey))
                        .ToArray(),
                    group.Where(row => row.IsIncludedColumn && row.ColumnName is not null)
                        .OrderBy(row => row.IndexColumnId)
                        .Select(row => row.ColumnName!)
                        .ToArray(),
                    TableScriptAnalyzer.NormalizeExpression(first.FilterDefinition));
            })
            .ToArray();

        const string keySql = """
                              SELECT
                                  constraint_name=KC.name,
                                  constraint_type=KC.type,
                                  column_name=C.name,
                                  key_ordinal=IC.key_ordinal,
                                  is_descending_key=IC.is_descending_key
                              FROM sys.key_constraints KC
                              INNER JOIN sys.index_columns IC ON IC.object_id=KC.parent_object_id AND IC.index_id=KC.unique_index_id AND IC.key_ordinal>0
                              INNER JOIN sys.columns C ON C.object_id=IC.object_id AND C.column_id=IC.column_id
                              WHERE KC.parent_object_id=@objectId
                              ORDER BY KC.name, IC.key_ordinal;
                              """;
        var keyRows = await sqlReader.QueryAsync(
            keySql,
            [new("@objectId", SqlDbType.Int, dbObject.ObjectId)],
            reader => new
            {
                Name = reader.GetString("constraint_name"),
                Type = reader.GetString("constraint_type").Trim() == "PK" ? "PRIMARY_KEY" : "UNIQUE",
                Column = reader.GetString("column_name"),
                Ordinal = reader.GetByte("key_ordinal"),
                Descending = reader.GetBoolean("is_descending_key")
            },
            cancellationToken);
        var keys = keyRows.GroupBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new TableKeyConstraintSpec(
                group.Key,
                group.First().Type,
                group.OrderBy(row => row.Ordinal).Select(row => new TableKeyColumnSpec(row.Column, row.Descending)).ToArray()))
            .ToArray();

        var defaults = columns
            .Where(column => !string.IsNullOrWhiteSpace(column.DefaultDefinition))
            .Select(column => new TableDefaultConstraintSpec(
                column.DefaultConstraintName,
                column.Name,
                column.DefaultDefinition!))
            .ToArray();
        const string checkSql = """
                                SELECT constraint_name=name, definition
                                FROM sys.check_constraints
                                WHERE parent_object_id=@objectId
                                ORDER BY name;
                                """;
        var checks = await sqlReader.QueryAsync(
            checkSql,
            [new("@objectId", SqlDbType.Int, dbObject.ObjectId)],
            reader => new TableCheckConstraintSpec(
                reader.GetString("constraint_name"),
                TableScriptAnalyzer.NormalizeExpression(reader.GetNullableString("definition"))),
            cancellationToken);

        const string foreignKeySql = """
                                     SELECT
                                         foreign_key_name=FK.name,
                                         parent_column=PC.name,
                                         referenced_schema=RS.name,
                                         referenced_table=RT.name,
                                         referenced_column=RC.name,
                                         constraint_column_id=FKC.constraint_column_id,
                                         delete_action=FK.delete_referential_action_desc,
                                         update_action=FK.update_referential_action_desc
                                     FROM sys.foreign_keys FK
                                     INNER JOIN sys.foreign_key_columns FKC ON FKC.constraint_object_id=FK.object_id
                                     INNER JOIN sys.columns PC ON PC.object_id=FKC.parent_object_id AND PC.column_id=FKC.parent_column_id
                                     INNER JOIN sys.tables RT ON RT.object_id=FK.referenced_object_id
                                     INNER JOIN sys.schemas RS ON RS.schema_id=RT.schema_id
                                     INNER JOIN sys.columns RC ON RC.object_id=FKC.referenced_object_id AND RC.column_id=FKC.referenced_column_id
                                     WHERE FK.parent_object_id=@objectId
                                     ORDER BY FK.name, FKC.constraint_column_id;
                                     """;
        var foreignKeyRows = await sqlReader.QueryAsync(
            foreignKeySql,
            [new("@objectId", SqlDbType.Int, dbObject.ObjectId)],
            reader => new
            {
                Name = reader.GetString("foreign_key_name"),
                ParentColumn = reader.GetString("parent_column"),
                ReferencedSchema = reader.GetString("referenced_schema"),
                ReferencedTable = reader.GetString("referenced_table"),
                ReferencedColumn = reader.GetString("referenced_column"),
                Ordinal = reader.GetInt32("constraint_column_id"),
                DeleteAction = reader.GetString("delete_action"),
                UpdateAction = reader.GetString("update_action")
            },
            cancellationToken);
        var foreignKeys = foreignKeyRows.GroupBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new TableForeignKeySpec(
                group.Key,
                group.OrderBy(row => row.Ordinal).Select(row => row.ParentColumn).ToArray(),
                group.First().ReferencedSchema,
                group.First().ReferencedTable,
                group.OrderBy(row => row.Ordinal).Select(row => row.ReferencedColumn).ToArray(),
                group.First().DeleteAction,
                group.First().UpdateAction))
            .ToArray();

        return new TableSchemaModel(
            dbObject.Schema,
            dbObject.Name,
            columns.ToArray(),
            indexes,
            keys,
            defaults,
            checks.ToArray(),
            foreignKeys,
            dbObject.Description);
    }
}
