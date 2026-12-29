using System.Diagnostics;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Mcp;

// This is a request-local view of the existing lease. It never owns a second catalog or pool.
internal sealed class ToolInvocation(ToolPolicy policy, RuntimeCatalog.RequestLease lease, SqlBackend target,
    SqlBackend? other, string? connection, ILogger logger)
{
    private const string Key = "SqlServerMcp.AuthorizedDatabase";
    internal ToolPolicy Policy => policy;
    internal RuntimeCatalog.RequestLease Lease => lease;
    internal SqlBackend Target => target;
    internal SqlBackend Other => other ?? throw V4Config.Invalid("Missing comparison target.");
    internal string Connection => connection ?? throw V4Config.Invalid("Missing connection.");

    internal static void Bind(RequestContext<CallToolRequestParams> context, ToolPolicy policy,
        RuntimeCatalog.RequestLease lease, SqlBackend target, SqlBackend? other, ILogger logger)
    {
        var connection = policy.Target == TargetKind.Connection
            ? context.Params!.Arguments!["connection"].GetString() : null;
        context.Items.Add(Key, new ToolInvocation(policy, lease, target, other, connection, logger));
    }

    internal static void Unbind(RequestContext<CallToolRequestParams> context) => context.Items.Remove(Key);

    internal static ToolInvocation Get(RequestContext<CallToolRequestParams> context, ToolPolicy expected)
    {
        if (!context.Items.TryGetValue(Key, out var value) || value is not ToolInvocation call ||
            !ReferenceEquals(call.Policy, expected) || context.Params?.Name != expected.Name)
            throw V4Config.Invalid("Missing or mismatched authorized target.");
        return call;
    }

    // Discovery and refresh stay synchronous so their task-support hints remain unchanged.
    internal CallToolResult OfflineResult(object body) =>
        JsonResponse.SuccessResult(policy.Name, body, target.Options, null, 0);

    internal Task<CallToolResult> RunObjectAsync(string schema, string name,
        Func<string, string, Task<object>> action, string? auditName = null) =>
        RunAsync(() =>
        {
            var options = target.Options;
            var (_, s, n) = options.ResolveQualifiedObject(options.Database, schema, name);
            return action(s, n);
        }, schema, name, auditName: auditName);

    internal async Task<CallToolResult> RunAsync<TResult>(Func<Task<TResult>> action,
        string? schema = null, string? objectName = null, string? sql = null,
        Func<string?>? resolvedSql = null, string? auditName = null) where TResult : notnull
    {
        var options = target.Options;
        var log = logger.ForContext("tool_name", auditName ?? policy.Name);
        if (policy.HasDatabase) log = log.ForContext("database", options.Database);
        if (objectName != null) log = log.ForContext("schema", schema).ForContext("object", objectName);
        if (options.Logging.LogSql && sql != null) log = log.ForContext("sql", SensitiveDataRedactor.Redact(sql));
        var timer = Stopwatch.StartNew();
        try
        {
            var body = await action();
            timer.Stop();
            var result = JsonResponse.SuccessResult(policy.Name, body, options,
                target.Connections.CachedUserName, timer.ElapsedMilliseconds, options.Database);
            new ResponseBudget(options.Limits.MaxResultMb).EnsureFits(JsonResponse.Measure(result));
            log.ForContext("elapsed_ms", timer.ElapsedMilliseconds).Information("MCP tool completed");
            return result;
        }
        catch (Exception error)
        {
            timer.Stop();
            var failure = SqlCommandFailure.Map(error);
            log.ForContext("elapsed_ms", timer.ElapsedMilliseconds)
                .ForContext("error_code", failure.ErrorCode)
                .ForContext("error_message", SensitiveDataRedactor.Redact(failure.Message))
                .Warning("MCP tool failed");
            var suggestions = await SuggestionsAsync(failure, resolvedSql?.Invoke() ?? sql);
            return JsonResponse.ErrorResult(policy.Name, failure.ErrorCode, failure.Message, options,
                target.Connections.CachedUserName, timer.ElapsedMilliseconds, failure.Detail,
                failure.Hint ?? SqlErrorCatalog.BuildSqlErrorHint(failure.ErrorCode),
                failure.SqlErrorNumber, failure.LineNumber, suggestions.Count > 0
                    ? suggestions
                    : SqlErrorCatalog.BuildSqlErrorSuggestions(failure.ErrorCode, options.Limits.MaxCommandTimeoutSeconds),
                failure.ErrorDetails, options.Database);
        }
    }

    private async Task<IReadOnlyList<string>> SuggestionsAsync(SqlMcpException error, string? sql)
    {
        // Reuse only this authorized target for column and object suggestions.
        if (error.Suggestions.Count != 0 || error.SqlErrorNumber is not (207 or 208) ||
            !policy.HasDatabase || !target.HasMetadata ||
            target.Options.Policy?.Has(SqlPermission.ViewDefinition) != true)
            return error.Suggestions;
        try
        {
            var line = policy.Name is "run_readonly_query" or "run_readonly_batch"
                ? error.LineNumber - 1 : error.LineNumber;
            return await target.Metadata.GetSqlErrorSuggestionsAsync(error.SqlErrorNumber.Value,
                error.Message, sql, CancellationToken.None, line);
        }
        catch (Exception lookup)
        {
            logger.ForContext("suggestion_error", lookup.GetType().Name).Debug("SQL error suggestion lookup failed");
            return [];
        }
    }
}
