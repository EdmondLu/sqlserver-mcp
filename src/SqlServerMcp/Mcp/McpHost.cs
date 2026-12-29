using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Mcp;

public static class McpHost
{
    internal const string ServerInstructions = "Prefer sqlFile and small edits for SQL over ~60 lines / 3 KB or repeated runs.";

    internal static void AddSqlServerMcp(this IServiceCollection services, ConnectionRegistry catalog)
    {
        var instructions = ToolCatalog.Instructions(catalog);
        var server = services.AddMcpServer(options =>
        {
            options.ScopeRequests = true;
            options.ServerInstructions = instructions;
        }).WithStdioServerTransport().ConfigureToolCallFilter();
        ToolCatalog.Register(server, catalog);
    }

    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        // SQL options are loaded once from --config. Default appsettings providers
        // would recursively watch the launcher's working directory, even when the
        // optional files do not exist. Never create those providers for this host.
        var configuration = new ConfigurationManager();
        configuration.AddEnvironmentVariables("DOTNET_");
        configuration.AddEnvironmentVariables();
        configuration.AddCommandLine(args);

        return Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ContentRootPath = AppContext.BaseDirectory,
            Configuration = configuration
        });
    }
}
