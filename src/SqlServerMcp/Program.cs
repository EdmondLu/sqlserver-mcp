using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Management;
using SqlServerMcp.Tools;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
try
{
    var path = CommandLineOptions.GetConfigPath(args, out var command);
    if (command.FirstOrDefault() is "manage" or "cred")
    {
        using var lifetime = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        return await LocalCommands.RunAsync(command, path, lifetime.Token);
    }

    if (command.Length != 0)
        throw V4Config.Invalid("Use --config <v4.json>, manage, or cred. Multiple v3 backends are no longer accepted.");

    var runtime = new RuntimeCatalog(new ConfigStore(path));
    var catalog = runtime.Snapshot();
    var logDirectory = Path.Combine(Path.GetDirectoryName(path)!, "logs");
    Directory.CreateDirectory(logDirectory);
    var logging = catalog.Config.Logging;
    Log.Logger = new LoggerConfiguration()
        .MinimumLevel.Information()
        .WriteTo.File(Path.Combine(logDirectory, "sqlserver_mcp-.log"),
            rollingInterval: RollingInterval.Day, fileSizeLimitBytes: logging.MaxFileSizeMb * 1024L * 1024L,
            retainedFileCountLimit: logging.MaxRetainedFiles, rollOnFileSizeLimit: true, shared: true,
            outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj} {Properties:j}{NewLine}")
        .CreateLogger();
    Log.Information("v4 non-read-only targets: {@Targets}", catalog.WritableTargets());

    var builder = McpHost.CreateBuilder(args);
    builder.Logging.ClearProviders();
    builder.Services.AddSerilog(Log.Logger, dispose: true);
    builder.Services.AddSingleton<Serilog.ILogger>(Log.Logger);
    builder.Services.AddSingleton(runtime);
    builder.Services.AddScoped<SqlRequestRoute>();
    builder.Services.AddScoped(sp => sp.GetRequiredService<SqlRequestRoute>().Service);
    var mcp = builder.Services.AddMcpServer(options =>
    {
        options.ScopeRequests = true;
        options.ServerInstructions = McpHost.ServerInstructions +
            " Use list_connections to discover targets. Supply connection and database explicitly. No default or automatic fallback.";
    }).WithStdioServerTransport().ConfigureToolCallFilter();
    V4Tools.Register(mcp, catalog);
    await builder.Build().RunAsync();
    return 0;
}
catch (SqlMcpException ex)
{
    Console.Error.WriteLine($"{ex.ErrorCode}: {ex.Message}");
    return 2;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Startup failed ({ex.GetType().Name}). Check configuration and local file permissions.");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}
