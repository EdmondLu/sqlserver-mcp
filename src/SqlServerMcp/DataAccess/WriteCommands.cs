using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;

namespace SqlServerMcp.DataAccess;

// The three opens have distinct authorization and connection intent, even for previews.
internal interface IWriteConnections
{
    Task<DbConnection> OpenDataAsync(SqlPermission required, CancellationToken token);
    Task<DbConnection> OpenInspectionAsync(string database, CancellationToken token);
    Task<DbConnection> OpenDeploymentAsync(string database, CancellationToken token);
    void RetireDataPool(DbConnection connection);
}

internal static class WriteCommands
{
    internal static DbCommand Create(DbConnection connection, DbTransaction? transaction, string sql, int timeout)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandType = CommandType.Text;
        command.CommandTimeout = timeout;
        return command;
    }

    internal static DbCommand CreateDeployment(
        DbConnection connection, DbTransaction? transaction, string sql, int timeout) =>
        Create(connection, transaction, sql, Math.Max(timeout, 30));

    internal static void ClearPool(DbConnection connection) => SqlConnection.ClearPool((SqlConnection)connection);

    internal static bool TryGetSqlError(Exception error, out int number, out int line)
    {
        if (error is SqlException sql)
        {
            number = sql.Number;
            line = sql.LineNumber;
            return true;
        }

        number = line = 0;
        return false;
    }

    internal static void ConfigureTargetCheck(DbCommand command, IEnumerable<string> targets)
    {
        // A two-part identifier can still name a synonym for a remote object. Check all
        // resolved targets in one round trip before the first change, including on dry runs.
        var placeholders = new List<string>();
        foreach (var name in targets.Distinct(StringComparer.Ordinal))
        {
            var parameter = $"@target{placeholders.Count}";
            // Two bracketed sysnames, allowing for every closing bracket to be doubled.
            command.Parameters.Add(new SqlParameter(parameter, SqlDbType.NVarChar, 2 * (128 * 2 + 2) + 1) { Value = name });
            placeholders.Add($"({parameter})");
        }
        command.CommandText = $"""
            SELECT CASE WHEN COUNT_BIG(*) = {placeholders.Count} THEN 1 ELSE 0 END
            FROM (VALUES {string.Join(", ", placeholders)}) AS targets(qualified_name)
            JOIN sys.tables AS t ON t.object_id = OBJECT_ID(targets.qualified_name, N'U')
            WHERE t.is_ms_shipped = 0 AND t.is_external = 0;
            """;
    }

    internal static DbParameter ConfigureCountedDml(DbCommand command, string sql)
    {
        // The driver total can include triggers, and NOCOUNT can suppress it entirely.
        // No intervening statement is allowed between the validated DML and ROWCOUNT_BIG().
        command.CommandText = sql + "\n;SET @__directRows = ROWCOUNT_BIG();";
        var count = new SqlParameter("@__directRows", SqlDbType.BigInt);
        count.Direction = ParameterDirection.Output;
        command.Parameters.Add(count);
        return count;
    }

    internal static void ConfigureProcedureCheck(DbCommand command, string schema, string name)
    {
        // Schema grants must not cover synonyms, system procedures or the sp_ fallback to master.
        command.CommandText = """
            SELECT 1 FROM sys.procedures AS p
            JOIN sys.schemas AS s ON s.schema_id = p.schema_id
            WHERE s.name = @schema AND p.name = @name AND p.type = 'P' AND p.is_ms_shipped = 0
              AND NOT EXISTS (SELECT 1 FROM sys.system_objects AS o WHERE o.name = p.name);
            """;
        command.Parameters.Add(new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = schema });
        command.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = name });
    }

    internal static DbParameter ConfigureRpc(
        DbCommand command, string schema, string name, IReadOnlyList<ProcedureInput> inputs)
    {
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = $"[{schema}].[{name}]";
        var status = new SqlParameter(ProcedureInput.ReturnCodeName, SqlDbType.Int)
        {
            Direction = ParameterDirection.ReturnValue
        };
        command.Parameters.Add(status);
        foreach (var input in inputs)
        {
            var parameter = new SqlParameter(input.Name, input.Type);
            if (input.Size is int size) parameter.Size = size;
            if (input.Precision is byte precision) parameter.Precision = precision;
            if (input.Scale is byte scale) parameter.Scale = scale;
            parameter.Value = input.Value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
        return status;
    }
}
