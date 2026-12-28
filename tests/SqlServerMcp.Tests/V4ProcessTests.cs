using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Management;

namespace SqlServerMcp.Tests;

public sealed class V4ProcessTests : IDisposable
{
    private const string connection = "fixture", database = "SampleDb";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sql-mcp-stdio-");

    public void Dispose() => _directory.Delete(recursive: true);

    private async Task WithServerAsync(Func<StdioClient, ConfigStore, Task> test)
    {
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

            await test(client, store);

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
    }

    [Fact]
    public Task StdioPublishesAndEnforcesTimeoutChangesOnTheNextCall() =>
        WithServerAsync(async (client, store) =>
        {
            var (config, revision) = store.Read();
            config.Connections[connection].Databases[database] = new DatabaseBinding();
            store.Save(config, revision);
            var info = await client.CallAsync("list_connections", new { });
            var limits = info.GetProperty("limits");
            Assert.Equal(60, limits.GetProperty("commandTimeoutSeconds").GetInt32());
            Assert.Equal(300, limits.GetProperty("maxCommandTimeoutSeconds").GetInt32());
            Assert.Equal(10, limits.GetProperty("connectTimeoutSeconds").GetInt32());
            Assert.Equal(5000, limits.GetProperty("lockTimeoutMs").GetInt32());

            foreach (var tool in new[] { "run_readonly_query", "run_readonly_batch", "explain_query_plan" })
            {
                await client.CallAsync(tool, new { connection, database, sql = "SELECT 1", timeoutSeconds = 300 },
                    "CREDENTIAL_NOT_FOUND");
                await client.CallAsync(tool, new { connection, database, sql = "SELECT 1", timeoutSeconds = 301 },
                    "CONFIG_INVALID");
            }

            config.Limits.CommandTimeoutSeconds = 20;
            config.Limits.MaxCommandTimeoutSeconds = 60;
            store.Save(config, info.GetProperty("revision").GetString()!);
            var updated = await client.CallAsync("list_connections", new { });
            Assert.False(updated.GetProperty("restartRequired").GetBoolean());
            Assert.Equal(20, updated.GetProperty("limits").GetProperty("commandTimeoutSeconds").GetInt32());
            Assert.Equal(60, updated.GetProperty("limits").GetProperty("maxCommandTimeoutSeconds").GetInt32());
            await client.CallAsync("run_readonly_query", new { connection, database, sql = "SELECT 1", timeoutSeconds = 61 },
                "CONFIG_INVALID");
        });

    [Fact]
    public Task StdioDiscoversTargetsAndEnforcesRevocationOnTheNextCallWithoutCredentials() =>
        WithServerAsync(async (client, store) =>
        {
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

            static JsonElement ListedDatabase(JsonElement catalog)
            {
                Assert.DoesNotContain("credential", catalog.GetRawText(), StringComparison.OrdinalIgnoreCase);
                var target = Assert.Single(catalog.GetProperty("connections").EnumerateArray());
                Assert.Equal(connection, target.GetProperty("connection").GetString());
                var db = Assert.Single(target.GetProperty("databases").EnumerateArray());
                Assert.Equal(database, db.GetProperty("database").GetString());
                return db;
            }
        });

    [Fact]
    public Task StdioChecksEveryPermissionBeforeCredentialsAndHonorsRevocation() =>
        WithServerAsync(async (client, store) =>
        {
            // This process has no vault. Passing authorization must stop at credential lookup.
            const string deploy = "deploy_tsql_script";
            object Preview(string script) => new { connection, database, script, dryRun = true };
            object Change(string sql) => new { connection, database, sql, dryRun = true };
            (string Grant, string Tool, object Arguments)[] cases =
            [
                ("SELECT", "run_readonly_query", new { connection, database, sql = "SELECT 1" }),
                ("VIEW DEFINITION", "get_dependencies", new { connection, database, name = "Sample", direction = "outgoing" }),
                ("SHOWPLAN", "explain_query_plan", new { connection, database, sql = "SELECT 1" }),
                ("INSERT", "execute_dml", Change("INSERT dbo.Sample(Id) VALUES (1)")),
                ("UPDATE", "execute_dml", Change("UPDATE dbo.Sample SET Qty = 1 WHERE Id = 1")),
                ("DELETE", "execute_dml", Change("DELETE dbo.Sample WHERE Id = 1")),
                ("EXECUTE", "execute_procedure", new { connection, database, procedure = "dbo.Seed", rollbackOnly = true }),
                ("PROCEDURE", deploy, Preview("CREATE PROCEDURE dbo.P AS SELECT 1")),
                ("FUNCTION", deploy, Preview("CREATE FUNCTION dbo.F() RETURNS int AS BEGIN RETURN 1; END")),
                ("VIEW", deploy, Preview("EXEC sys.sp_refreshview N'dbo.V'")),
                ("TRIGGER", deploy, Preview("CREATE TRIGGER dbo.Tr ON dbo.Sample AFTER INSERT AS BEGIN SET NOCOUNT ON; END")),
                ("TYPE", deploy, Preview("CREATE TYPE dbo.Ids AS TABLE (Id int)")),
                ("CREATE TABLE", deploy, Preview("CREATE TABLE dbo.Sample (Id int)")),
                ("ALTER TABLE", deploy, Preview("ALTER TABLE dbo.Sample ADD Qty int NULL")),
                ("MANAGE INDEX", deploy, Preview("CREATE INDEX IX_Sample ON dbo.Sample(Id)")),
                ("DROP INDEX", deploy, Preview("DROP INDEX IX_Sample ON dbo.Sample"))
            ];
            Assert.Equal(DatabasePolicy.Names.Keys.Order(), cases.Select(item => item.Grant).Order());
            foreach (var (grant, tool, arguments) in cases)
            {
                string[] prerequisites = grant == "SHOWPLAN" ? ["SELECT"] : [];
                SavePermissions([.. prerequisites, grant]);
                await client.CallAsync(tool, arguments, "CREDENTIAL_NOT_FOUND");
                SavePermissions(prerequisites);
                await client.CallAsync(tool, arguments, tool == deploy ? "DEPLOYMENT_NOT_ALLOWED" : "SQL_GUARD_REJECTED");
            }

            void SavePermissions(string[] permissions)
            {
                var (config, revision) = store.Read();
                config.Profiles["writer"] = new PermissionProfile { Permissions = permissions, AllowedProcedures = ["dbo.Seed"] };
                store.Save(config, revision);
            }
        });

    [Fact]
    public Task StdioReportsPendingRestartWhileBlockingDatabaseCalls() =>
        WithServerAsync(async (client, store) =>
        {
            var (config, initial) = store.Read();
            config.Response.Format = "dual";
            store.Save(config, initial);
            var current = await client.CallAsync("list_connections", new { }, format: "dual");
            var effective = current.GetProperty("revision").GetString()!;

            // The pending save must not change the active response format either.
            config.Response.Format = "content_json";
            config.Connections["extra"] = config.Connections[connection];
            config.Connections.Remove(connection);
            config.Logging.MaxRetainedFiles++;
            store.Save(config, effective);

            var catalog = await client.CallAsync("list_connections", new { }, format: "dual");
            Assert.True(catalog.GetProperty("restartRequired").GetBoolean());
            Assert.Equal(JsonValueKind.Null, catalog.GetProperty("limits").ValueKind);
            Assert.Equal(effective, catalog.GetProperty("effectiveRevision").GetString());
            Assert.Equal(store.Read().Revision, catalog.GetProperty("savedRevision").GetString());
            Assert.Equal(new[] { "connections", "logging" },
                catalog.GetProperty("restartReasons").EnumerateArray().Select(x => x.GetString()).Order());
            Assert.Empty(catalog.GetProperty("connections").EnumerateArray());
            Assert.Empty(catalog.GetProperty("nonReadOnly").EnumerateArray());
            var invalidList = await client.CallAsync("list_connections", new { connection, database }, "CONFIG_INVALID", "dual");
            Assert.False(invalidList.TryGetProperty("connectionContext", out _));

            var blocked = await client.CallAsync("test_connection", new { connection, database }, "CONFIG_INVALID", "dual");
            Assert.Contains("Restart", blocked.GetProperty("message").GetString());
            Assert.False(blocked.TryGetProperty("connectionContext", out _));
            await client.CallAsync("reload_connection", new { connection }, "CONFIG_INVALID", "dual");
        });

    [Fact]
    public Task StdioEarlyErrorsFollowFormatChangesAndOnlyIdentifyKnownTargets() =>
        WithServerAsync(async (client, store) =>
        {
            foreach (var format in new[] { "structured_only", "dual", "content_json" })
            {
                var (config, revision) = store.Read();
                config.Response.Format = format;
                store.Save(config, revision);

                var missing = await client.CallAsync("test_connection", new { connection }, "CONFIG_INVALID", format);
                Assert.False(missing.TryGetProperty("connectionContext", out _));
                var unknown = await client.CallAsync("test_connection",
                    new { connection, database = "MissingDb" }, "CONFIG_INVALID", format);
                Assert.False(unknown.TryGetProperty("connectionContext", out _));
                foreach (var tool in new[] { "list_connections", "reload_connection", "inspect_report_payload" })
                {
                    var invalid = await client.CallAsync(tool, new { connection, database }, "CONFIG_INVALID", format);
                    Assert.False(invalid.TryGetProperty("connectionContext", out _));
                }

                // The fixture grants INSERT and CREATE TABLE but no SELECT.
                var denied = await client.CallAsync("run_readonly_query",
                    new { connection, database, sql = "SELECT 1" }, "SQL_GUARD_REJECTED", format);
                var target = denied.GetProperty("connectionContext");
                Assert.Equal(connection, target.GetProperty("connection").GetString());
                Assert.Equal(database, target.GetProperty("database").GetString());
            }
        });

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

        public async Task<JsonElement> CallAsync(string name, object arguments, string? expectedError = null,
            string format = "content_json")
        {
            var result = await RequestAsync("tools/call", new { name, arguments });
            var failed = result.TryGetProperty("isError", out var flag) && flag.GetBoolean();
            Assert.True(failed == (expectedError != null), $"{name}: {result}");
            var structured = result.TryGetProperty("structuredContent", out var body);
            Assert.True(structured == (format != "content_json"), $"{name} expected {format}: {result}");
            var content = result.GetProperty("content").EnumerateArray();
            if (format == "structured_only")
                Assert.Empty(content);
            else
            {
                var block = Assert.Single(content);
                Assert.Equal("text", block.GetProperty("type").GetString());
                var text = JsonElement.Parse(block.GetProperty("text").GetString()!);
                if (format == "dual") Assert.True(JsonElement.DeepEquals(body, text));
                body = text;
            }
            if (expectedError != null)
                Assert.Equal(expectedError, body.GetProperty("errorCode").GetString());
            return body;
        }
    }
}
