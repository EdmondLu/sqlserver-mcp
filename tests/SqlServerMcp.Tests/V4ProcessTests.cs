using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Management;

namespace SqlServerMcp.Tests;

public sealed class V4ProcessTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sql-mcp-stdio-");

    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public async Task StdioDiscoversTargetsAndEnforcesRevocationOnTheNextCallWithoutCredentials()
    {
        const string connection = "fixture", database = "SampleDb";
        var store = new ConfigStore(Path.Combine(_directory.FullName, "v4.json"));
        var config = new V4Config
        {
            ConfigVersion = 1,
            ToolGroups = ["core", "fastreport"],
            Profiles = new() { ["writer"] = new() { Permissions = ["CREATE TABLE", "INSERT"] } },
            Connections = new()
            {
                [connection] = new()
                {
                    Server = "offline.invalid", CredentialId = "absent",
                    Databases = new() { [database] = new() { Profile = "writer" } }
                }
            }
        };
        store.Save(config, "new");

        // The project reference brings the executable assembly and runtime files into the test output.
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        using var server = Process.Start(new ProcessStartInfo(dotnet)
        {
            ArgumentList = { typeof(V4Config).Assembly.Location, "--config", store.FilePath },
            WorkingDirectory = _directory.FullName,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false),
            RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
            RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8
        })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = new StdioClient(server, timeout.Token);
        try
        {
            const string protocolVersion = "2025-11-25";
            var hello = await client.RequestAsync("initialize", new
            {
                protocolVersion, capabilities = new { }, clientInfo = new { name = "stdio-test", version = "1.0" }
            });
            Assert.Equal(protocolVersion, hello.GetProperty("protocolVersion").GetString());
            Assert.True(hello.GetProperty("capabilities").TryGetProperty("tools", out _));
            await client.SendAsync(new { jsonrpc = "2.0", method = "notifications/initialized" });

            var tools = (await client.RequestAsync("tools/list", new { })).GetProperty("tools")
                .EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
            foreach (var name in new[] { "list_connections", "deploy_tsql_script", "execute_dml", "inspect_report_payload" })
                Assert.Contains(name, tools);

            var before = await client.CallAsync("list_connections", new { });
            Assert.Single(before.GetProperty("nonReadOnly").EnumerateArray());
            var writable = ListedDatabase(before);
            Assert.Equal("writer", writable.GetProperty("profile").GetString());
            var permissions = writable.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()).ToArray();
            Assert.Contains("CREATE TABLE", permissions);
            Assert.Contains("INSERT", permissions);

            // Revoke both permissions atomically. No reload request, delay or second handshake.
            var (updated, revision) = store.Read();
            updated.Connections[connection].Databases[database] = new DatabaseBinding();
            store.Save(updated, revision);
            foreach (var dryRun in new[] { true, false })
            {
                await client.CallAsync("deploy_tsql_script",
                    new { connection, database, script = "CREATE TABLE dbo.Sample(Id int);", dryRun },
                    "DEPLOYMENT_NOT_ALLOWED");
                await client.CallAsync("execute_dml",
                    new { connection, database, sql = "INSERT INTO dbo.Sample(Id) VALUES (1);", dryRun },
                    "SQL_GUARD_REJECTED");
            }

            var after = await client.CallAsync("list_connections", new { });
            Assert.Empty(after.GetProperty("nonReadOnly").EnumerateArray());
            var db = ListedDatabase(after);
            Assert.Equal("readonly", db.GetProperty("profile").GetString());
            Assert.True(db.GetProperty("readOnly").GetBoolean());

            var report = await client.CallAsync("inspect_report_payload", new
            {
                reportStringBase64 = SampleReport(), targetElementName = "ReportPage"
            });
            var inspection = report.GetProperty("inspection");
            Assert.Equal("Report", inspection.GetProperty("rootName").GetString());
            Assert.True(inspection.GetProperty("targetNodeUnique").GetBoolean());
            Assert.False(report.TryGetProperty("connectionContext", out _));

            server.StandardInput.Close();
            await server.WaitForExitAsync(timeout.Token);
            Assert.True(server.ExitCode == 0, await client.Errors);
            Assert.False(File.Exists(store.VaultPath));
        }
        finally
        {
            if (!server.HasExited)
            {
                server.Kill(entireProcessTree: true);
                await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        static JsonElement ListedDatabase(JsonElement catalog)
        {
            Assert.DoesNotContain("credential", catalog.GetRawText(), StringComparison.OrdinalIgnoreCase);
            var target = Assert.Single(catalog.GetProperty("connections").EnumerateArray());
            Assert.Equal(connection, target.GetProperty("connection").GetString());
            var db = Assert.Single(target.GetProperty("databases").EnumerateArray());
            Assert.Equal(database, db.GetProperty("database").GetString());
            return db;
        }
    }

    private static string SampleReport()
    {
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionMode.Compress, leaveOpen: true))
            gzip.Write("<Report><ReportPage Name=\"Sample\"/></Report>"u8);
        return Convert.ToBase64String(compressed.ToArray());
    }

    private sealed class StdioClient(Process server, CancellationToken token)
    {
        private int _id;
        public Task<string> Errors { get; } = server.StandardError.ReadToEndAsync().WaitAsync(token);

        public Task SendAsync(object message) =>
            server.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message)).WaitAsync(token);

        public async Task<JsonElement> RequestAsync(string method, object parameters)
        {
            var id = ++_id;
            await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters });
            while (await server.StandardOutput.ReadLineAsync().WaitAsync(token) is { } line)
            {
                var response = JsonElement.Parse(line);
                Assert.Equal("2.0", response.GetProperty("jsonrpc").GetString());
                if (!response.TryGetProperty("id", out var responseId))
                {
                    Assert.StartsWith("notifications/", response.GetProperty("method").GetString());
                    continue;
                }
                Assert.Equal(id, responseId.GetInt32());
                Assert.False(response.TryGetProperty("error", out _), line);
                return response.GetProperty("result");
            }
            throw new EndOfStreamException($"MCP closed stdout during {method}. {await Errors}");
        }

        public async Task<JsonElement> CallAsync(string name, object arguments, string? expectedError = null)
        {
            var result = await RequestAsync("tools/call", new { name, arguments });
            var content = Assert.Single(result.GetProperty("content").EnumerateArray());
            Assert.Equal("text", content.GetProperty("type").GetString());
            var text = content.GetProperty("text").GetString()!;
            var failed = result.TryGetProperty("isError", out var flag) && flag.GetBoolean();
            Assert.True(failed == (expectedError != null), $"{name}: {text}");
            var body = JsonElement.Parse(text);
            if (expectedError != null)
                Assert.Equal(expectedError, body.GetProperty("errorCode").GetString());
            return body;
        }
    }
}
