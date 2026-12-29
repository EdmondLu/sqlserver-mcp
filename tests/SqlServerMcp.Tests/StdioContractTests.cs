using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SqlServerMcp.Tests;

public sealed class StdioContractTests : IDisposable
{
    private static readonly string[] AllGroups = ["core", "lowcode", "fastreport"];
    private static readonly object Target = new { connection = "lab", database = "SampleDb" };
    private static readonly object Extra = new { connection = "lab", database = "SampleDb", extra = true };
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sql-mcp-contract-");
    private string ConfigPath => Path.Combine(_directory.FullName, "fixture.json");

    public void Dispose() => _directory.Delete(recursive: true);

    // Deliberately write the wire fixture without any production model or config writer.
    private string Save(string[] groups, bool pair, string format = "content_json")
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            configVersion = 1, toolGroups = groups, response = new { format },
            // Reverse order so that sorted enums and target listings are observable.
            connections = pair ? JsonNode.Parse("""
                {
                  "mirror": {"server":"mirror.invalid","credentialId":"missing-mirror",
                             "databases":{"SampleDb":{"profile":"metadata-only"}}},
                  "lab": {"server":"lab.invalid","credentialId":"missing-lab","databases":{"SampleDb":{}}}
                }
                """) : new JsonObject()
        });
        File.WriteAllBytes(ConfigPath, bytes);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    [Theory]
    [InlineData(false, 27, "core")]
    [InlineData(false, 31, "core", "lowcode")]
    [InlineData(false, 31, "core", "fastreport")]
    [InlineData(false, 35, "core", "lowcode", "fastreport")]
    [InlineData(true, 27, "core")]
    [InlineData(true, 31, "core", "lowcode")]
    [InlineData(true, 31, "core", "fastreport")]
    [InlineData(true, 35, "core", "lowcode", "fastreport")]
    public Task DiscoveryMatchesOriginalProcess(bool pair, int count, params string[] groups)
    {
        var revision = Save(groups, pair);
        return WithServerAsync(async client =>
        {
            var result = await client.RequestAsync("tools/list", new { });
            Assert.Single(result);
            var tools = result["tools"]!.AsArray().ToDictionary(t => t!["name"]!.GetValue<string>(), StringComparer.Ordinal);
            var expected = StdioBaseline.Tools.Where(t => groups.Contains(t.Group)).ToArray();
            Assert.Equal(count, tools.Count);
            Assert.Equal(expected.Select(t => t.Name).Order(StringComparer.Ordinal), tools.Keys.Order(StringComparer.Ordinal));
            foreach (var tool in expected)
                AssertDigest(tool.Name, pair ? tool.Pair : tool.Empty, tools[tool.Name]!);

            AssertConnections(await client.CallAsync("list_connections", new { }, error: false), groups, pair, revision);
        });
    }

    [Fact]
    public Task EveryToolRejectsUnexpectedArgumentsBeforeExecution()
    {
        Save(AllGroups, pair: true);
        return WithServerAsync(async client =>
        {
            foreach (var tool in StdioBaseline.Tools)
            {
                var error = await client.CallAsync(tool.Name, new { extra = true });
                AssertDigest(tool.Name, tool.Invalid, error);
            }
        });
    }

    [Theory]
    [InlineData("content_json")]
    [InlineData("structured_only")]
    [InlineData("dual")]
    public Task TestConnectionIdentifiesOnlyKnownTargets(string format)
    {
        Save(AllGroups, pair: true, format);
        return WithServerAsync(async client =>
        {
            Task<JsonObject> Call(object args) => client.CallAsync("test_connection", args, format);

            AssertError(await Call(Target), "The requested credential was not found.", known: true, code: "CREDENTIAL_NOT_FOUND");
            AssertError(await Call(new { connection = "LAB", database = "SampleDb" }), "Unknown connection.");
            AssertError(await Call(new { connection = "lab", database = "sampledb" }),
                "Unknown connection or database. Use list_connections for exact target names.");
            AssertError(await Call(new { connection = 42, database = "SampleDb" }), "Explicit 'connection' is required.");
            AssertError(await Call(new { connection = "lab", database = " " }), "Explicit 'database' is required.");

            foreach (var args in new object[] { new { connection = "lab" }, new { connection = "lab", database = (string?)null } })
                AssertError(await Call(args), "Missing required parameter(s) for tool 'test_connection': database.",
                    detail: "Missing required parameter(s): database.", missing: ["database"]);

            AssertExtra(await Call(Extra), known: true);
            AssertExtra(await Call(new { connection = "lab", database = "Missing", extra = true }), known: false);
        });
    }

    [Fact]
    public async Task HotFormatAppliesBeforeValidationButPendingRestartWinsAndKeepsActiveFormat()
    {
        Save(AllGroups, pair: true);
        string pending = "";
        await WithServerAsync(async client =>
        {
            AssertExtra(await client.CallAsync("test_connection", Extra), known: true);
            const string active = "structured_only";
            var current = Save(AllGroups, pair: true, active);
            AssertExtra(await client.CallAsync("test_connection", Extra, active), known: true);
            AssertConnections(await client.CallAsync("list_connections", new { }, active, error: false), AllGroups, true, current);

            pending = Save(AllGroups, pair: false, "dual");
            foreach (var args in new[] { Extra, Target })
                AssertError(await client.CallAsync("test_connection", args, active),
                    "Connection names, tools or logging changed. Restart MCP and refresh the tool catalog.");
            AssertConnections(await client.CallAsync("list_connections", new { }, active, error: false),
                AllGroups, false, current, pending);
            var list = StdioBaseline.Tools.Single(t => t.Name == "list_connections");
            AssertDigest(list.Name, list.Invalid, await client.CallAsync(list.Name, new { extra = true }, active));
        });

        await WithServerAsync(async client =>
        {
            AssertConnections(await client.CallAsync("list_connections", new { }, "dual", error: false), AllGroups, false, pending);
            AssertError(await client.CallAsync("test_connection", Target, "dual"), "Unknown connection.");
        });
    }

    private static void AssertConnections(JsonObject actual, string[] groups, bool pair, string revision, string? pending = null)
    {
        AssertJson(new JsonObject
        {
            ["revision"] = revision, ["effectiveRevision"] = revision, ["savedRevision"] = pending ?? revision,
            ["restartRequired"] = pending != null,
            ["restartReasons"] = pending == null ? new JsonArray() : new JsonArray("connections"),
            ["limits"] = pending == null ? JsonNode.Parse("""
                {"commandTimeoutSeconds":60,"maxCommandTimeoutSeconds":300,"connectTimeoutSeconds":10,"lockTimeoutMs":5000}
                """) : null,
            ["connections"] = pair ? JsonNode.Parse("""
                [
                  {"connection":"lab","description":"","tags":[],"databases":[
                    {"database":"SampleDb","profile":"readonly","readOnly":true,
                     "permissions":["SELECT","VIEW DEFINITION","SHOWPLAN"],"extensions":[],
                     "allowCrossDatabase":false,"allowTempBatch":true,"indirectWriteRisk":false}
                  ]},
                  {"connection":"mirror","description":"","tags":[],"databases":[
                    {"database":"SampleDb","profile":"metadata-only","readOnly":true,
                     "permissions":["VIEW DEFINITION"],"extensions":[],
                     "allowCrossDatabase":false,"allowTempBatch":false,"indirectWriteRisk":false}
                  ]}
                ]
                """) : new JsonArray(),
            ["nonReadOnly"] = new JsonArray(), ["toolGroups"] = JsonSerializer.SerializeToNode(groups)
        }, actual);
    }

    private static void AssertExtra(JsonObject actual, bool known) =>
        AssertError(actual, "Unknown parameter(s) for tool 'test_connection': extra.", known,
            detail: "Unknown parameter(s): 'extra'.", unknown: ["extra"]);

    private static void AssertError(JsonObject actual, string message, bool known = false, string code = "CONFIG_INVALID",
        string? detail = null, string[]? missing = null, string[]? unknown = null)
    {
        var expected = new JsonObject
        {
            ["ok"] = false, ["errorCode"] = code, ["sqlErrorNumber"] = null, ["message"] = message,
            ["lineNumber"] = null, ["detail"] = detail, ["suggestions"] = new JsonArray(),
            ["hint"] = detail == null ? null :
                "Pass only declared parameter names for 'test_connection'. Allowed parameters: database, connection.",
            ["errorDetails"] = detail == null ? null : new JsonObject
            {
                ["stage"] = "argument_validation",
                ["missingParameters"] = JsonSerializer.SerializeToNode(missing ?? []),
                ["unknownParameters"] = JsonSerializer.SerializeToNode(unknown ?? []),
                ["requiredParameters"] = new JsonArray("connection", "database"),
                ["allowedParameters"] = new JsonArray("database", "connection")
            }
        };
        if (known)
        {
            var context = actual["connectionContext"]!.AsObject();
            _ = context["asOfTime"]!.GetValue<DateTimeOffset>();
            Assert.True(context["elapsedMs"]!.GetValue<long>() >= 0);
            context.Remove("asOfTime");
            context.Remove("elapsedMs");
            expected["connectionContext"] = JsonNode.Parse("""
                {"connection":"lab","profile":"readonly","server":"lab.invalid","database":"SampleDb",
                 "readOnly":true,"applicationIntent":"ReadOnly","login":null,"isolationLevel":"READ COMMITTED"}
                """);
        }
        AssertJson(expected, actual);
    }

    private static void AssertJson(JsonNode expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"Expected {expected}\nActual {actual}");

    private static readonly JsonSerializerOptions CompactUtf8 = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static void AssertDigest(string name, string expected, JsonNode actual)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(Ordered(actual), CompactUtf8);
        var digest = Convert.ToBase64String(SHA256.HashData(json));
        Assert.True(expected == digest, $"{name}: expected {expected}, got {digest}\n{actual}");

        static object? Ordered(JsonNode? node) => node switch
        {
            JsonObject obj => obj.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => Ordered(p.Value)),
            JsonArray array => array.Select(Ordered).ToArray(),
            _ => node
        };
    }

    private async Task WithServerAsync(Func<Client, Task> test)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        using var process = Process.Start(new ProcessStartInfo(dotnet)
        {
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "sqlserver_mcp.dll"), "--config", ConfigPath },
            WorkingDirectory = _directory.FullName, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false),
            RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
            RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8
        })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        var client = new Client(process, timeout.Token);
        try
        {
            var hello = await client.RequestAsync("initialize", new
            {
                protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "contract", version = "1.0" }
            });
            AssertJson(JsonSerializer.SerializeToNode(new
            {
                protocolVersion = "2025-11-25",
                capabilities = new { logging = new { }, tools = new { listChanged = true } },
                serverInfo = new { name = "sqlserver_mcp", version = "4.0.0.0" },
                instructions = "Supply connection and database explicitly. No default or fallback. Use list_connections if unsure. " +
                    "Read known procedure/view logic with get_module_definition. Combine independent metadata reads in batch_metadata. " +
                    "Use run_readonly_query for data or exact counts. Prefer sqlFile and small edits for SQL over ~60 lines / 3 KB or repeated runs."
            })!, hello);
            await client.SendAsync(new { jsonrpc = "2.0", method = "notifications/initialized" });
            await test(client);

            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, await errors);
            Assert.Null(await process.StandardOutput.ReadLineAsync(timeout.Token));
            Assert.False(File.Exists(ConfigPath + ".vault"));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private sealed class Client(Process process, CancellationToken token)
    {
        private int _id;

        public Task SendAsync(object message) =>
            process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);

        public async Task<JsonObject> RequestAsync(string method, object parameters)
        {
            var id = ++_id;
            await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters });
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                var response = JsonNode.Parse(line)!.AsObject();
                Assert.Equal("2.0", response["jsonrpc"]!.GetValue<string>());
                if (!response.ContainsKey("id"))
                {
                    Assert.StartsWith("notifications/", response["method"]!.GetValue<string>());
                    continue;
                }
                Assert.Equal(id, response["id"]!.GetValue<int>());
                Assert.True(response.Count == 3 && response["result"] is JsonObject, line);
                return response["result"]!.AsObject();
            }
            throw new EndOfStreamException($"MCP closed stdout during {method}.");
        }

        public async Task<JsonObject> CallAsync(string name, object arguments, string format = "content_json", bool error = true)
        {
            var result = await RequestAsync("tools/call", new { name, arguments });
            Assert.Equal(error, result["isError"]!.GetValue<bool>());
            Assert.Equal(format == "content_json" ? 2 : 3, result.Count);
            var content = result["content"]!.AsArray();
            if (format == "structured_only")
            {
                Assert.Empty(content);
                return result["structuredContent"]!.AsObject();
            }
            var block = Assert.Single(content)!.AsObject();
            Assert.Equal(2, block.Count);
            Assert.Equal("text", block["type"]!.GetValue<string>());
            var body = JsonNode.Parse(block["text"]!.GetValue<string>())!.AsObject();
            if (format == "dual") AssertJson(body, result["structuredContent"]);
            return body;
        }
    }
}
