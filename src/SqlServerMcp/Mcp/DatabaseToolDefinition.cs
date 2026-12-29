using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Features.Diagnostics;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Mcp;

// The declaration describes a single-database read. Keep the SDK signature flat and
// asynchronous. There is no mutable bound target on the singleton tool.
internal sealed record DatabaseToolDefinition<TResult>(
    DatabaseOperation Operation, string Description,
    Func<ISingleRowQuery, CancellationToken, Task<TResult>> Handler) where TResult : notnull
{
    internal McpServerTool Create(string[] connections)
    {
        var tool = McpServerTool.Create(InvokeAsync, new McpServerToolCreateOptions
        {
            Name = Operation.Name, Description = Description, ReadOnly = true, Metadata = [Operation]
        });
        // Retain SDK property order for error hints. Add targets in the catalog's required order.
        var root = JsonNode.Parse(tool.ProtocolTool.InputSchema.GetRawText())!.AsObject();
        if (root["required"] is JsonArray required)
        {
            for (var i = required.Count - 1; i >= 0; i--)
                if (required[i]!.GetValue<string>() is "database" or "connection") required.RemoveAt(i);
        }
        DatabaseTools.AddTargetParameters(root, connections);
        tool.ProtocolTool.InputSchema = JsonSerializer.SerializeToElement(root);
        return tool;
    }

    private Task<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> context,
        string database, string connection, CancellationToken cancellationToken) =>
        DatabaseTools.ExecuteAsync(this, context, new TargetId(connection, database), cancellationToken);
}

internal static class DatabaseTools
{
    internal static readonly DatabaseToolDefinition<ConnectionIdentity> TestConnection = new(
        DatabaseOperation.TestConnection,
        "Test the SQL Server connection and return server, database, login, and database user.",
        ConnectionProbeService.ProbeAsync);

    private const string BindingKey = "SqlServerMcp.AuthorizedDatabase";
    private sealed record Binding(DatabaseOperation Operation, SqlBackend Target, ILogger Logger);

    // Binding is scoped to the message, inside the existing filter's single snapshot lease.
    internal static async ValueTask<CallToolResult> RunBoundAsync(RequestContext<CallToolRequestParams> context,
        DatabaseOperation operation, SqlBackend target, ILogger logger, McpRequestHandler<CallToolRequestParams, CallToolResult> next,
        CancellationToken cancellationToken)
    {
        context.Items.Add(BindingKey, new Binding(operation, target, logger));
        try { return await next(context, cancellationToken); }
        finally { context.Items.Remove(BindingKey); }
    }

    internal static async Task<CallToolResult> ExecuteAsync<TResult>(DatabaseToolDefinition<TResult> definition,
        RequestContext<CallToolRequestParams> context, TargetId id, CancellationToken cancellationToken) where TResult : notnull
    {
        if (!context.Items.TryGetValue(BindingKey, out var value) || value is not Binding binding ||
            binding.Operation != definition.Operation || binding.Target.Connections.Executor.Endpoint.Id != id)
            throw V4Config.Invalid("Missing or mismatched authorized database target.");

        var name = definition.Operation.Name;
        var database = id.Database;
        var target = binding.Target;
        var executor = target.Connections.Executor;
        var options = target.Options;
        var log = binding.Logger.ForContext("tool_name", name).ForContext("database", database);
        var timer = Stopwatch.StartNew();
        try
        {
            var body = await definition.Handler(executor, cancellationToken);
            timer.Stop();
            var result = JsonResponse.SuccessResult(name, body, options,
                executor.CachedUserName, timer.ElapsedMilliseconds, database);
            new ResponseBudget(options.Limits.MaxResultMb).EnsureFits(JsonResponse.Measure(result));
            log.ForContext("elapsed_ms", timer.ElapsedMilliseconds).Information("MCP tool completed");
            return result;
        }
        catch (Exception error)
        {
            timer.Stop();
            var failure = error switch
            {
                SqlMcpException sql => sql,
                OperationCanceledException => new SqlMcpException(ErrorCodes.SqlTimeout,
                    "Operation was cancelled.", error.Message),
                _ => new SqlMcpException(ErrorCodes.UnknownError, "Unexpected MCP tool error.", error.Message)
            };
            log.ForContext("elapsed_ms", timer.ElapsedMilliseconds)
                .ForContext("error_code", failure.ErrorCode)
                .ForContext("error_message", SensitiveDataRedactor.Redact(failure.Message))
                .Warning("MCP tool failed");
            return JsonResponse.ErrorResult(name, failure.ErrorCode, failure.Message, options,
                executor.CachedUserName, timer.ElapsedMilliseconds, failure.Detail,
                failure.Hint ?? SqlErrorCatalog.BuildSqlErrorHint(failure.ErrorCode),
                failure.SqlErrorNumber, failure.LineNumber, failure.Suggestions.Count > 0
                    ? failure.Suggestions
                    : SqlErrorCatalog.BuildSqlErrorSuggestions(failure.ErrorCode, options.Limits.MaxCommandTimeoutSeconds),
                failure.ErrorDetails, database);
        }
    }

    internal static void AddTargetParameters(JsonObject root, string[] names,
        bool connectionOnly = false, bool comparison = false)
    {
        var properties = root["properties"]!.AsObject();
        var required = root["required"] is JsonArray a ? a : new JsonArray();
        void Target(string key, bool isConnection)
        {
            var field = new JsonObject
            {
                ["type"] = "string",
                ["minLength"] = 1,
                ["description"] = isConnection ? "ID from list_connections." : "Physical database name."
            };
            if (isConnection && names.Length > 0) field["enum"] = JsonSerializer.SerializeToNode(names);
            properties[key] = field;
            if (!required.Any(x => x?.GetValue<string>() == key)) required.Add(key);
        }
        Target("connection", true);
        if (!connectionOnly) Target("database", false);
        if (comparison)
        {
            Target("otherConnection", true);
            Target("otherDatabase", false);
        }
        if (root["required"] is null) root["required"] = required;
        root["additionalProperties"] = false;
    }
}
