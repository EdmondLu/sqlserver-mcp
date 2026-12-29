using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Runtime;

namespace SqlServerMcp.Mcp;

public static class McpToolCallFilter
{
    public static IMcpServerBuilder ConfigureToolCallFilter(this IMcpServerBuilder builder)
    {
        return builder.WithRequestFilters(filters => filters.AddCallToolFilter(Apply));
    }

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Apply(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next)
    {
        return async (context, cancellationToken) =>
        {
            if (context.MatchedPrimitive is not McpServerTool tool)
            {
                return await next(context, cancellationToken);
            }

            var stopwatch = Stopwatch.StartNew();
            var router = context.Services?.GetService<RuntimeCatalog>();
            IResponseContext options = router?.Current.Offline ?? OfflineResponse.Default;
            TargetSqlExecutor? executor = null;
            var logger = context.Services?.GetService<ILogger>();
            var toolName = context.Params?.Name ?? tool.ProtocolTool.Name;
            var arguments = context.Params?.Arguments;

            try
            {
                var policy = tool.Metadata.OfType<ToolPolicy>().SingleOrDefault();
                using var lease = router?.Acquire(discovery: policy == ToolPolicy.List && toolName == policy.Name);
                if (lease != null)
                {
                    if (policy is null || policy.Name != toolName || toolName != tool.ProtocolTool.Name ||
                        !ReferenceEquals(policy, ToolPolicy.For(toolName)))
                        throw V4Config.Invalid("The selected tool and requested operation differ.");
                    options = lease.Registry.ResponseOptionsFor(policy.HasDatabase ? arguments : null);
                }

                var validation = ToolArgumentValidator.ValidateAndSanitizeArguments(
                    toolName, tool.ProtocolTool.InputSchema, arguments);
                if (validation.Failure is not null)
                {
                    stopwatch.Stop();
                    return ToolFailureMapper.FromFilter(toolName, validation.Failure, tool.ProtocolTool.InputSchema,
                        options, executor?.CachedUserName, stopwatch.ElapsedMilliseconds, logger);
                }

                if (validation.SanitizedArguments is not null && context.Params is not null)
                {
                    context.Params.Arguments = validation.SanitizedArguments;
                }

                if (lease is null) return await next(context, cancellationToken);

                var snapshot = lease.Registry;
                var inputs = context.Params?.Arguments;
                var (target, comparison) = snapshot.Authorize(policy!, inputs);
                options = target is null ? snapshot.Offline : target.Options;
                executor = target?.Executor;
                var services = context.Services!;
                var targetLogger = services.GetRequiredService<ILogger>()
                    .ForContext("connection", target?.Options.ConnectionName ?? string.Empty);
                ToolInvocation.Bind(context, policy!, lease, target, comparison, targetLogger);
                try
                {
                    return await next(context, cancellationToken);
                }
                finally
                {
                    ToolInvocation.Unbind(context);
                    if (target is not null && policy!.Invalidates(inputs))
                    {
                        snapshot.InvalidateMetadata(target);
                        var current = router!.Current;
                        if (!ReferenceEquals(current, snapshot)) current.InvalidateMetadata(target);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (McpProtocolException)
            {
                throw;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                return ToolFailureMapper.FromFilter(toolName, ex, tool.ProtocolTool.InputSchema,
                    options, executor?.CachedUserName, stopwatch.ElapsedMilliseconds, logger);
            }
        };
    }
}
