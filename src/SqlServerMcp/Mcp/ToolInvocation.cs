using System.Diagnostics;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Runtime;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Mcp;

// This is a request-local view of the existing lease. It never owns a second catalog or pool.
internal sealed class ToolInvocation(ToolPolicy policy, RuntimeCatalog.RequestLease lease, TargetRuntime? target,
    TargetRuntime? other, string? connection, ILogger logger)
{
    private const string Key = "SqlServerMcp.AuthorizedDatabase";
    internal ToolPolicy Policy => policy;
    internal RuntimeCatalog.RequestLease Lease => lease;
    internal TargetRuntime Target => target ?? throw V4Config.Invalid("Missing database target.");
    internal IResponseContext Response => target is null ? lease.Registry.Offline : target.Options;
    internal TargetRuntime Other => other ?? throw V4Config.Invalid("Missing comparison target.");
    internal string Connection => connection ?? throw V4Config.Invalid("Missing connection.");

    internal static void Bind(RequestContext<CallToolRequestParams> context, ToolPolicy policy,
        RuntimeCatalog.RequestLease lease, TargetRuntime? target, TargetRuntime? other, ILogger logger)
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
        ToolResponse.SuccessResult(policy.Name, body, lease.Registry.Offline, null, 0);

    internal Task<CallToolResult> RunObjectAsync(string schema, string name,
        Func<string, string, Task<object>> action, string? auditName = null) =>
        RunAsync(() =>
        {
            var options = Target.Options;
            var (_, s, n) = options.ResolveQualifiedObject(options.Database, schema, name);
            return action(s, n);
        }, schema, name, auditName: auditName);

    internal async Task<CallToolResult> RunAsync<TResult>(Func<Task<TResult>> action,
        string? schema = null, string? objectName = null, string? sql = null,
        Func<string?>? resolvedSql = null, string? auditName = null, string? procedure = null,
        bool deploymentPreview = false) where TResult : notnull
    {
        var options = Response;
        var log = logger.ForContext("tool_name", auditName ?? policy.Name);
        if (policy.HasDatabase) log = log.ForContext("database", Target.Options.Database);
        var write = policy.WriteOperation;
        bool? readOnlyOverride = write == null || deploymentPreview ? null : false;
        if (write != null)
        {
            // Rollback-only DML and RPC are still writes. Never log caller arguments or driver text.
            log = log.ForContext("operation", write);
            if (procedure != null)
            {
                try
                {
                    var safe = GuardedDataProcedure.Authorize(procedure, null, Target.Options.Policy);
                    log = log.ForContext("procedure", $"{safe.Schema}.{safe.Name}");
                }
                catch (SqlMcpException) { /* The guarded operation reports the validation error. */ }
            }
        }
        else
        {
            if (objectName != null) log = log.ForContext("schema", schema).ForContext("object", objectName);
            if (lease.Registry.Config.Logging.LogSql && sql != null) log = log.ForContext("sql", SensitiveDataRedactor.Redact(sql));
        }
        var timer = Stopwatch.StartNew();
        try
        {
            var body = await action();
            timer.Stop();
            var result = ToolResponse.SuccessResult(policy.Name, body, options,
                target?.Executor.CachedUserName, timer.ElapsedMilliseconds, readOnlyOverride);
            // Guarded changes check their response before commit. A new post-commit size
            // error would hide a successful write or an unconfirmed deployment inspection.
            if (write == null)
                new ResponseBudget(options.Limits.MaxResultMb).EnsureFits(ToolResponse.Measure(result),
                    hint: policy.Name == "batch_metadata"
                        ? "Split the batch into smaller requests or narrow the selected fields and line ranges."
                        : null);
            log.ForContext("elapsed_ms", timer.ElapsedMilliseconds).Information("MCP tool completed");
            return result;
        }
        catch (Exception error)
        {
            timer.Stop();
            var failure = SqlCommandFailure.Map(error);
            var failed = log.ForContext("elapsed_ms", timer.ElapsedMilliseconds)
                .ForContext("error_code", failure.ErrorCode);
            if (write == null) failed = failed.ForContext("error_message", SensitiveDataRedactor.Redact(failure.Message));
            failed.Warning("MCP tool failed");
            return await ToolFailureMapper.FromInvocationAsync(policy, target, options, failure, logger,
                resolvedSql?.Invoke() ?? sql, timer.ElapsedMilliseconds, readOnlyOverride);
        }
    }
}
