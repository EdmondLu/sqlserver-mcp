using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

public sealed class McpHostTests
{
    [Fact]
    public void CreateBuilder_DoesNotRegisterFileConfigurationOrActivateWatcher()
    {
        var builder = McpHost.CreateBuilder(["--hostBuilder:reloadConfigOnChange", "true"]);
        using var host = builder.Build();

        Assert.DoesNotContain(builder.Configuration.Sources, source => source is FileConfigurationSource);
        var provider = Assert.IsType<PhysicalFileProvider>(builder.Environment.ContentRootFileProvider);
        // This property reads initialization state without creating the watcher.
        var field = typeof(PhysicalFileProvider).GetField("_fileWatcherInitialized",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        Assert.False((bool)field.GetValue(provider)!);
    }

    [Fact]
    public void CreateBuilder_PinsContentRootButPreservesCommandLineConfiguration()
    {
        var builder = McpHost.CreateBuilder([
            "--contentRoot", Path.GetTempPath(), "--config", "sample.json",
            "--environment", "Production"]);
        using var host = builder.Build();

        Assert.Equal(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
            Path.TrimEndingDirectorySeparator(builder.Environment.ContentRootPath));
        Assert.Equal("sample.json", builder.Configuration["config"]);
        Assert.Equal(Environments.Production, builder.Environment.EnvironmentName);
    }
}
