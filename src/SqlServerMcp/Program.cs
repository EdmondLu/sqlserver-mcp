using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Tools;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

var configPath = CommandLineOptions.GetConfigPath(args);
SqlServerMcpOptions options;
SqlServerRouter router;

try
{
    options = SqlServerMcpOptions.Load(configPath);
    var readOnly = CommandLineOptions.GetReadOnlyConfigPaths(args).Select(SqlServerMcpOptions.Load);
    router = new SqlServerRouter(options, readOnly, PlatformCredentialReader.Create());
}
catch (Exception ex)
{
    Console.Error.WriteLine($"CONFIG_INVALID: {ex.Message}");
    return 2;
}

Directory.CreateDirectory(options.Runtime.LogDirectory);
Directory.CreateDirectory(options.Runtime.CacheDirectory);
Directory.CreateDirectory(options.Runtime.TempDirectory);
if (options.Deployment.IsEnabled && !string.IsNullOrWhiteSpace(options.Deployment.ResolvedBackupDirectory))
{
    Directory.CreateDirectory(options.Deployment.ResolvedBackupDirectory);
}

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .WriteTo.File(
        Path.Combine(options.Runtime.LogDirectory, "sqlserver_mcp-.log"),
        rollingInterval: RollingInterval.Day,
        fileSizeLimitBytes: options.Logging.MaxFileSizeMb * 1024L * 1024L,
        retainedFileCountLimit: options.Logging.MaxRetainedFiles,
        rollOnFileSizeLimit: true,
        shared: true,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
    .CreateLogger();

try
{
    var builder = McpHost.CreateBuilder(args);

    // stdout is reserved for MCP stdio protocol. All app logs go to files.
    builder.Logging.ClearProviders();
    builder.Services.AddSerilog(Log.Logger, dispose: true);

    builder.Services.AddSingleton(router);
    builder.Services.AddScoped<SqlRequestRoute>();
    builder.Services.AddScoped(sp => sp.GetRequiredService<SqlRequestRoute>().Service);

    var mcpBuilder = builder.Services
        .AddMcpServer(o =>
        {
            o.ScopeRequests = true;
            o.ServerInstructions = router.Instructions;
        })
        .WithStdioServerTransport()
        .ConfigureToolCallFilter();
    SqlServerDeploymentTools.ConfigureServerTools(mcpBuilder, options);

    await builder.Build().RunAsync();
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "SQL Server MCP terminated unexpectedly");
    Console.Error.WriteLine($"UNKNOWN_ERROR: {ex.Message}");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}
