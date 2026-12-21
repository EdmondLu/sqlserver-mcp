using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace SqlServerMcp.Infrastructure;

public static class McpHost
{
    internal const string ServerInstructions = "Prefer sqlFile and small edits for SQL over ~60 lines / 3 KB or repeated runs.";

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
