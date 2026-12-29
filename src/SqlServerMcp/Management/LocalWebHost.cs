using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SqlServerMcp.Configuration;

namespace SqlServerMcp.Management;

internal static class LocalWebHost
{
    // Allow the store's maximum plus the JSON wrapper and revision.
    internal const int MaxBodyBytes = ConfigStore.MaxBytes + 1024;

    internal static WebApplicationBuilder CreateBuilder()
    {
        // No appsettings, file watching, user secrets, URL overrides, development
        // exception pages or request logs. Only serve embedded resources.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
            ApplicationName = typeof(LocalWebHost).Assembly.GetName().Name
        });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.None);
        builder.Host.UseConsoleLifetime(options => options.SuppressStatusMessages = true);
        builder.WebHost.UseKestrelCore().ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxConcurrentConnections = 32;
            server.Limits.MaxRequestBodySize = MaxBodyBytes;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            server.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
            server.Listen(IPAddress.Loopback, 0, endpoint => endpoint.Protocols = HttpProtocols.Http1);
        });
        return builder;
    }

    internal static async Task RunAsync(LocalManagementActions service, TextWriter output,
        CancellationToken cancellationToken)
    {
        await using var app = CreateBuilder().Build();
        var session = new LocalSession(TimeProvider.System);
        var api = new LocalWebApi(service, session, TimeProvider.System);
        app.Run(api.HandleAsync);
        await app.StartAsync(cancellationToken);

        var origin = app.Urls.Single();
        output.WriteLine($"在本机浏览器中打开以下一次性链接，{LocalSession.EntryLifetime.TotalMinutes} 分钟内有效。");
        output.WriteLine($"{origin}/#token={session.EntryToken}");
        output.WriteLine($"请勿分享链接。登录后会话有效期为 {LocalSession.SessionLifetime.TotalMinutes} 分钟。按 Ctrl+C 退出。");
        await output.FlushAsync(cancellationToken);

        // Stop the listener once even the latest possible session has expired.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(LocalSession.EntryLifetime + LocalSession.SessionLifetime);
        await app.WaitForShutdownAsync(lifetime.Token);
    }
}
