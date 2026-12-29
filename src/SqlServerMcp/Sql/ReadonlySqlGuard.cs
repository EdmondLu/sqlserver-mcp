using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

public sealed class ReadonlySqlGuard
{
    private const int MaxBatchStatements = 150;

    private readonly SqlServerMcpOptions _options;

    public ReadonlySqlGuard(SqlServerMcpOptions options)
    {
        _options = options;
    }

    public void ValidateReadonlyQuery(string sql, string? currentDatabase = null)
    {
        ValidateReadonlySelect(
            sql,
            "Only one read-only SELECT or WITH CTE query is supported.",
            isRemote: false,
            currentDatabase);
    }

    public void ValidateShowplanQuery(string sql, string? currentDatabase = null)
    {
        ValidateReadonlySelect(
            sql,
            "Only one read-only SELECT or WITH CTE query can be explained.",
            isRemote: false,
            currentDatabase, SqlPermission.Select | SqlPermission.Showplan);
    }

    public void ValidateReadonlyBatch(string sql, string? currentDatabase = null)
    {
        var script = ReadonlySqlParser.ParseBatch(sql);

        if (script.Batches.Count != 1)
        {
            throw GuardRejected(
                [$"Batch separator count produced {script.Batches.Count} batches; exactly one executable batch is required."],
                script.Batches.Sum(batch => batch.Statements.Count));
        }

        // ScriptDom traverses both branches, block contents and predicates for each visitor.
        var batchVisitor = new ReadonlyBatchVisitor();
        script.Accept(batchVisitor);
        var statementCount = batchVisitor.StatementCount;
        if (statementCount == 0 || statementCount > MaxBatchStatements)
        {
            throw GuardRejected(
                [$"Statement count {statementCount} is outside the allowed range 1..{MaxBatchStatements}."],
                statementCount);
        }

        if (!batchVisitor.HasResultSet)
        {
            batchVisitor.Errors.Add("At least one SELECT result set is required.");
        }

        var effectiveDatabase = string.IsNullOrWhiteSpace(currentDatabase)
            ? _options.Database
            : currentDatabase;
        var objectVisitor = new GuardVisitor(
            _options.Security, _options.GetEffectiveAllowedDatabases(),
            isRemote: false,
            currentDatabase: effectiveDatabase);
        script.Accept(objectVisitor);
        var allErrors = batchVisitor.Errors.Concat(objectVisitor.Errors).Distinct().ToArray();
        if (allErrors.Length > 0)
        {
            throw GuardRejected(allErrors, statementCount, objectVisitor);
        }
    }

    private static SqlMcpException GuardRejected(
        IReadOnlyList<string> reasons,
        int statementCount,
        GuardVisitor? visitor = null)
    {
        const string baseHint = "Use SELECT result sets, IF/BEGIN..END, DECLARE, SET @local, safe session options such as SET NOCOUNT ON, CREATE/SELECT INTO local #temp, CREATE INDEX ON #temp, DROP TABLE #temp, TRUNCATE TABLE #temp, and INSERT/UPDATE/DELETE on local #temp or @table variables. The MCP-owned transaction is always rolled back. Use schema.object only after confirming the configured database is the intended target.";

        return new SqlMcpException(
            ErrorCodes.SqlGuardRejected,
            "SQL batch was rejected by read-only guard.",
            string.Join("; ", reasons),
            visitor?.RejectionHint(baseHint) ?? baseHint,
            errorDetails: new
            {
                stage = "ast_validation",
                statementCount,
                reasons,
                permanentWritesAllowed = false,
                dynamicSqlAllowed = false,
                explicitTransactionsAllowed = false
            });
    }

    private void ValidateReadonlySelect(string sql, string parseHint, bool isRemote,
        string? currentDatabase = null, SqlPermission crossDatabasePermissions = SqlPermission.Select)
    {
        var script = ReadonlySqlParser.ParseSelect(sql, parseHint);

        var statements = script.Batches.SelectMany(batch => batch.Statements).ToList();
        const string singleSelectHint = "Submit one SELECT query at a time, or use run_readonly_batch for multi-SELECT queries or DECLARE/SET/#temp diagnostic batches.";
        if (statements.Count != 1)
        {
            throw new SqlMcpException(
                ErrorCodes.SqlGuardRejected,
                "SQL was rejected by read-only guard.",
                "Only a single SELECT statement is allowed.",
                singleSelectHint);
        }

        if (statements[0] is not SelectStatement selectStatement)
        {
            throw new SqlMcpException(
                ErrorCodes.SqlGuardRejected,
                "SQL was rejected by read-only guard.",
                $"{statements[0].GetType().Name} statements are not allowed.",
                singleSelectHint);
        }

        if (selectStatement.Into is not null)
        {
            throw new SqlMcpException(
                ErrorCodes.SqlGuardRejected,
                "SQL was rejected by read-only guard.",
                "SELECT INTO is not allowed.",
                "Remove INTO and return rows directly.");
        }

        var effectiveDatabase = string.IsNullOrWhiteSpace(currentDatabase)
            ? _options.Database
            : currentDatabase;
        var visitor = new GuardVisitor(
            _options.Security, _options.GetEffectiveAllowedDatabases(),
            isRemote,
            remoteSql => ValidateReadonlySelect(
                remoteSql,
                "The OPENQUERY text must contain one read-only SELECT or WITH CTE query.",
                isRemote: true,
                effectiveDatabase, crossDatabasePermissions),
            effectiveDatabase, crossDatabasePermissions);
        selectStatement.Accept(visitor);

        if (visitor.Errors.Count > 0)
        {
            const string defaultHint = "Use only objects inside the configured database and avoid write or server-level operations. Database-qualified names are rejected when cross-database access is disabled, even when the qualifier names the current database. After verifying the configured target, use schema.object; do not remove a qualifier that points to a different database.";

            throw new SqlMcpException(
                ErrorCodes.SqlGuardRejected,
                "SQL was rejected by read-only guard.",
                string.Join("; ", visitor.Errors),
                visitor.RejectionHint(defaultHint),
                errorDetails: new { stage = "ast_validation", reasons = visitor.Errors.ToArray() });
        }
    }
}
