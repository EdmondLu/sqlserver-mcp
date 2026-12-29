using SqlServerMcp.Configuration;
using SqlServerMcp.Core;

namespace SqlServerMcp.Tests;

// Use the same configVersion 1 validation and compilation as the application. No live credentials.
internal static class TestTarget
{
    internal static CompiledTarget Create(
        string database = "SampleDb", string connection = "sample", string server = "offline.invalid",
        PermissionProfile? profile = null, LimitOptions? limits = null, string format = ResponseOptions.ContentJson,
        string? configPath = null, string[]? siblings = null)
    {
        var databases = new Dictionary<string, DatabaseBinding>
        {
            [database] = new() { Profile = profile == null ? "readonly" : "custom" }
        };
        foreach (var other in siblings ?? []) databases.Add(other, new());
        var config = new V4Config
        {
            ConfigVersion = 1,
            Limits = limits ?? new(),
            Response = new() { Format = format },
            Connections = new()
            {
                [connection] = new() { Server = server, CredentialId = "unused", Databases = databases }
            }
        };
        if (profile != null) config.Profiles.Add("custom", profile);
        return ConfigCompiler.Compile(config, configPath ?? Path.Combine(Path.GetTempPath(), "test.json"))
            .Targets.Single(t => t.Database == database);
    }
}
