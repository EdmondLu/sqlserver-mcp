using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using SqlServerMcp.Configuration;
using SqlServerMcp.Credentials;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Management;

namespace SqlServerMcp.Tests;

public sealed class LocalManagementWebTests
{
    private const int Port = 32123;
    private const string Host = "127.0.0.1:32123";
    private const string Origin = "http://" + Host;
    private const string Credentials = """{"id":"sample","userName":"sample-user","password":"  synthetic-value  ","revision":"r1","vaultRevision":"v1","mode":"update"}""";
    private const string Target = """{"connection":"sample","database":"example","revision":"r1"}""";

    private sealed class Clock : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public long Ticks { get; set; }
        public override long GetTimestamp() => Ticks;
    }

    private readonly Clock _clock = new();
    private readonly LocalManagementStub _stub = new();
    private readonly LocalSession _session;
    private readonly LocalWebApi _api;
    private string? _cookie;
    private string? _csrf;

    public LocalManagementWebTests()
    {
        _session = new LocalSession(_clock);
        _api = new LocalWebApi(_stub.Actions, _session, _clock);
    }

    private async Task<HttpResponse> SendAsync(string path, string? body = null,
        Action<DefaultHttpContext>? change = null, LocalWebApi? api = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.LocalIpAddress = IPAddress.Loopback;
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Connection.LocalPort = Port;
        var request = context.Request;
        request.Scheme = "http";
        request.Headers.Host = Host;
        request.Path = path;
        request.Method = body is null ? "GET" : "POST";
        request.Headers["Sec-Fetch-Site"] = "same-origin";
        if (_cookie is not null)
        {
            request.Headers.Cookie = _cookie;
        }
        if (body is not null)
        {
            request.Headers.Origin = Origin;
            if (_csrf is not null)
            {
                request.Headers["X-CSRF-Token"] = _csrf;
            }
            request.ContentType = "application/json; charset=utf-8";
            request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            request.ContentLength = request.Body.Length;
        }
        context.Response.Body = new MemoryStream();
        change?.Invoke(context);
        await (api ?? _api).HandleAsync(context);
        return context.Response;
    }

    private static string Body(HttpResponse response) =>
        Encoding.UTF8.GetString(((MemoryStream)response.Body).ToArray());

    private static JsonElement Json(HttpResponse response)
    {
        Assert.StartsWith("application/json", response.ContentType);
        return JsonSerializer.Deserialize<JsonElement>(Body(response));
    }

    private static void CheckError(int status, HttpResponse response)
    {
        Assert.Equal(status, response.StatusCode);
        var field = Assert.Single(Json(response).EnumerateObject());
        Assert.Equal("error", field.Name);
        Assert.False(string.IsNullOrEmpty(field.Value.GetString()));
        Assert.Equal("no-store", response.Headers.CacheControl.ToString());
    }

    private static void CheckConflict(HttpResponse response)
    {
        CheckError(409, response);
        Assert.Equal("配置或凭据状态已变化，请刷新后核对并重试。", Json(response).GetProperty("error").GetString());
    }

    private sealed class MemoryKeys : IVaultKeyStore
    {
        private readonly Dictionary<Guid, byte[]> _keys = new();
        internal Action? OnRead { get; set; }
        public void Create(Guid keyId, byte[] key) => _keys.Add(keyId, key.ToArray());
        public void Read(Guid keyId, byte[] destination)
        {
            _keys[keyId].CopyTo(destination, 0);
            OnRead?.Invoke();
        }
    }

    private sealed class LocalStore : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("management-web-");
        internal MemoryKeys Keys { get; } = new();
        internal VaultFile File { get; }
        internal CredentialVault Vault { get; }
        internal ManagementService Manager { get; }

        internal LocalStore()
        {
            var store = new ConfigStore(Path.Combine(_directory.FullName, "config.json"));
            File = new VaultFile(store.VaultPath);
            Vault = new CredentialVault(store.VaultPath, Keys);
            Manager = new ManagementService(store, Vault);
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }

    private async Task LoginAsync()
    {
        var entry = _session.EntryToken!;
        var result = await SendAsync("/api/session", JsonSerializer.Serialize(new { token = entry }));
        Assert.Equal(200, result.StatusCode);
        var setCookie = Assert.Single(result.Headers.SetCookie)!;
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/api", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", setCookie, StringComparison.OrdinalIgnoreCase);
        _cookie = setCookie.Split(';')[0];
        _csrf = Json(result).GetProperty("csrf").GetString()!;
        Assert.Single(Json(result).EnumerateObject());
        Assert.DoesNotContain(entry, setCookie);
        Assert.DoesNotContain(entry, Body(result));
        Assert.DoesNotContain(_csrf, setCookie);
        Assert.DoesNotContain(_cookie.Split('=')[1], Body(result));
    }

    [Fact]
    public async Task OnlyAuthenticatedStateReturnsCsrfAndManagementSnapshot()
    {
        CheckError(401, await SendAsync("/api/state"));
        CheckError(401, await SendAsync("/api/session", """{"token":"wrong"}"""));
        var entry = JsonSerializer.Serialize(new { token = _session.EntryToken });
        await LoginAsync();
        CheckError(401, await SendAsync("/api/session", entry));
        CheckError(401, await SendAsync("/api/state", change: c => c.Request.Headers.Cookie = _cookie + "x"));
        Assert.Equal(0, _stub.Reads);

        var result = await SendAsync("/api/state");
        Assert.Equal(200, result.StatusCode);
        var data = Json(result);
        Assert.Equal(7, data.EnumerateObject().Count());
        Assert.Equal(1, data.GetProperty("config").GetProperty("configVersion").GetInt32());
        Assert.True(data.GetProperty("builtins").TryGetProperty("readonly", out _));
        Assert.Equal("sample", Assert.Single(data.GetProperty("credentials").EnumerateArray()).GetString());
        Assert.Equal("r1", data.GetProperty("revision").GetString());
        Assert.Equal("v1", data.GetProperty("vaultRevision").GetString());
        Assert.Equal("activation", data.GetProperty("activation").GetString());
        Assert.Equal(_csrf, data.GetProperty("csrf").GetString());
        Assert.DoesNotContain("password", Body(result), StringComparison.OrdinalIgnoreCase);

        _clock.Ticks += LocalSession.SessionLifetime.Ticks;
        CheckError(401, await SendAsync("/api/state"));
        CheckError(401, await SendAsync("/api/credentials", Credentials));
        Assert.Equal(1, _stub.Reads);
        Assert.Null(_stub.Credential);
    }

    private sealed class SlowUpload(Clock clock) : MemoryStream(Encoding.UTF8.GetBytes(Credentials))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            clock.Ticks += LocalSession.SessionLifetime.Ticks;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    public async Task CredentialsAreNotChangedWhenSessionExpiresDuringUpload()
    {
        await LoginAsync();
        CheckError(401, await SendAsync("/api/credentials", Credentials, c => c.Request.Body = new SlowUpload(_clock)));
        Assert.Null(_stub.Credential);
    }

    [Fact]
    public async Task EntryExpiresAndConcurrentRedemptionsHaveOneWinner()
    {
        var expired = new LocalSession(_clock);
        _clock.Ticks += LocalSession.EntryLifetime.Ticks;
        Assert.False(expired.TryExchange(expired.EntryToken, out _, out _));

        var session = new LocalSession(_clock);
        var token = session.EntryToken;
        var attempts = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(i => Task.Run(() => session.TryExchange(token, out _, out _))));
        Assert.Single(attempts, won => won);
        Assert.Null(session.EntryToken);
    }

    [Theory]
    [InlineData("localhost:32123", Origin)]
    [InlineData("127.0.0.1:32124", Origin)]
    [InlineData("example.invalid:32123", "http://example.invalid:32123")]
    [InlineData(Host, "http://127.0.0.1:32124")]
    [InlineData(Host, "https://127.0.0.1:32123")]
    [InlineData(Host, "null")]
    [InlineData(Host, null)]
    public async Task SessionExchangeRequiresExactHostAndOrigin(string host, string? origin)
    {
        var entry = JsonSerializer.Serialize(new { token = _session.EntryToken });
        CheckError(403, await SendAsync("/api/session", entry, c =>
        {
            c.Request.Headers.Host = host;
            c.Request.Headers.Origin = origin;
            c.Request.Headers["X-Forwarded-Host"] = Host;
        }));
        await LoginAsync();
    }

    [Fact]
    public async Task CookieAloneDoesNotAuthorizeCrossOriginReadsOrWrites()
    {
        await LoginAsync();
        CheckError(403, await SendAsync("/api/state", change: c => c.Request.Headers.Origin = "null"));
        CheckError(403, await SendAsync("/api/state", change: c => c.Request.Headers["Sec-Fetch-Site"] = "same-site"));
        CheckError(403, await SendAsync("/api/state", change: c => c.Connection.RemoteIpAddress = IPAddress.IPv6Loopback));
        CheckError(403, await SendAsync("/api/credentials", Credentials, c => c.Request.Headers.Remove("Origin")));
        CheckError(403, await SendAsync("/api/credentials", Credentials, c => c.Request.Headers.Origin = new[] { Origin, Origin }));
        CheckError(403, await SendAsync("/api/credentials", Credentials, c => c.Request.Headers.Remove("X-CSRF-Token")));
        CheckError(403, await SendAsync("/api/credentials", Credentials, c => c.Request.Headers["X-CSRF-Token"] = "wrong"));
        CheckError(403, await SendAsync("/api/credentials", Credentials, c => c.Request.Headers["X-CSRF-Token"] = new[] { _csrf, _csrf }));
        CheckError(401, await SendAsync("/api/credentials", Credentials, c => c.Request.Headers.Remove("Cookie")));
        Assert.Equal(0, _stub.Reads);
        Assert.Null(_stub.Credential);
    }

    [Fact]
    public async Task ConcurrentCreatesHaveOneWinnerAndUpdateRequiresAnExistingId()
    {
        await LoginAsync();
        using var local = new LocalStore();
        var api = new LocalWebApi(new LocalManagementActions(local.Manager), _session, _clock);
        var state = local.Manager.GetState();
        var revision = state.Revision;
        var vaultRevision = state.VaultRevision;
        Assert.Equal("new", revision);
        Assert.Equal("missing", vaultRevision);
        Task<HttpResponse> Write(string id, string userName, string mode) =>
            SendAsync("/api/credentials", JsonSerializer.Serialize(new
            {
                id, userName, password = "synthetic-value", revision, vaultRevision, mode
            }), api: api);

        var results = await Task.WhenAll(
            Task.Run(() => Write("shared", "first", "create")),
            Task.Run(() => Write("SHARED", "second", "create")));
        Assert.Single(results, r => r.StatusCode == 200);
        CheckConflict(Assert.Single(results, r => r.StatusCode != 200));
        Assert.Equal(results[0].StatusCode == 200 ? "first" : "second",
            local.Vault.ReadGenericCredential("shared").UserName);
        CheckConflict(await Write("another", "stale", "create"));
        vaultRevision = local.Manager.GetState().VaultRevision;
        CheckConflict(await Write("Shared", "duplicate", "create"));
        Assert.Equal(200, (await Write("Shared", "replacement", "update")).StatusCode);
        Assert.Equal("replacement", local.Vault.ReadGenericCredential("shared").UserName);
        local.Manager.RemoveCredential("SHARED");
        vaultRevision = local.Manager.GetState().VaultRevision;
        CheckConflict(await Write("shared", "stale", "update"));
        CheckConflict(await SendAsync("/api/credentials/delete",
            JsonSerializer.Serialize(new { id = "shared", revision, vaultRevision }), api: api));
        Assert.Empty(local.Manager.GetState().Credentials);
    }

    [Fact]
    public async Task StateReportsIdsAndCiphertextRevisionFromOneSnapshot()
    {
        await LoginAsync();
        using var local = new LocalStore();
        var api = new LocalWebApi(new LocalManagementActions(local.Manager), _session, _clock);
        local.Manager.SetCredential("first", "private-user", "synthetic-value");
        var original = local.File.Revision();
        // Publish a second envelope after the first has been read, during key lookup.
        local.Keys.OnRead = () =>
        {
            local.Keys.OnRead = null;
            local.Manager.SetCredential("second", "private-user", "synthetic-value");
        };
        var response = await SendAsync("/api/state", api: api);
        var state = Json(response);
        Assert.Equal("first", Assert.Single(state.GetProperty("credentials").EnumerateArray()).GetString());
        Assert.Equal(original, state.GetProperty("vaultRevision").GetString());
        Assert.DoesNotContain("private-user", Body(response));
        Assert.DoesNotContain("synthetic-value", Body(response));
        var latest = local.Manager.GetState();
        Assert.Equal(["first", "second"], latest.Credentials);
        Assert.NotEqual(original, latest.VaultRevision);
        Assert.Equal(local.File.Revision(), latest.VaultRevision);
        local.Manager.SetCredential("second", "private-user", "synthetic-value");
        Assert.NotEqual(latest.VaultRevision, local.Manager.GetState().VaultRevision);
    }

    [Fact]
    public async Task RotationRejectsStaleUpdateAndDeleteWithoutChangingTheNewCredential()
    {
        await LoginAsync();
        using var local = new LocalStore();
        var manager = local.Manager;
        var api = new LocalWebApi(new LocalManagementActions(manager), _session, _clock);
        manager.SaveConfig(V4Config.Empty(), "new");
        manager.SetCredential("shared", "example", "value-A");
        var before = manager.GetState();
        var revision = before.Revision;
        Task<HttpResponse> Update(string vaultRevision, string password) =>
            SendAsync("/api/credentials", JsonSerializer.Serialize(new
            {
                id = "shared", mode = "update", userName = "example", password, revision, vaultRevision
            }), api: api);
        Task<HttpResponse> Delete(string vaultRevision) => SendAsync("/api/credentials/delete",
            JsonSerializer.Serialize(new { id = "SHARED", revision, vaultRevision }), api: api);

        Assert.Equal(200, (await Update(before.VaultRevision, "value-B")).StatusCode);
        var after = manager.GetState();
        Assert.Equal(revision, after.Revision);
        Assert.NotEqual(before.VaultRevision, after.VaultRevision);
        CheckConflict(await Update(before.VaultRevision, "value-C"));
        CheckConflict(await Delete(before.VaultRevision));
        Assert.Equal(after.VaultRevision, local.File.Revision());
        Assert.Equal("value-B", local.Vault.ReadGenericCredential("shared").Password);
        Assert.Equal(200, (await Delete(after.VaultRevision)).StatusCode);
        Assert.Empty(manager.GetState().Credentials);
    }

    [Fact]
    public async Task ChangedServerRejectsStaleTestsAndWritesBeforeUsingCredentials()
    {
        await LoginAsync();
        using var local = new LocalStore();
        var manager = local.Manager;
        var api = new LocalWebApi(new LocalManagementActions(manager), _session, _clock);
        static V4Config Config(string server)
        {
            var config = V4Config.Empty();
            config.Connections["sample"] = new ConnectionDefinition
            {
                Server = server, CredentialId = "missing", Databases = new() { ["example"] = new() }
            };
            return config;
        }

        manager.SaveConfig(Config("old.invalid"), "new");
        var state = manager.GetState();
        Assert.Contains("list_connections", state.Activation);
        Assert.Contains("连接测试", state.Activation);
        manager.SaveConfig(Config("changed.invalid"), state.Revision);

        Task<HttpResponse> Test(string revision) => SendAsync("/api/test",
            JsonSerializer.Serialize(new { connection = "sample", database = "example", revision }), api: api);
        CheckConflict(await Test(state.Revision));
        var missing = await Test(manager.GetState().Revision);
        CheckError(400, missing);
        Assert.Contains("找不到", Json(missing).GetProperty("error").GetString());

        CheckConflict(await SendAsync("/api/config",
            JsonSerializer.Serialize(new { state.Config, state.Revision }, V4Config.JsonOptions), api: api));
        manager.SetCredential("existing", "original", "synthetic-value");
        var vaultRevision = manager.GetState().VaultRevision;
        CheckConflict(await SendAsync("/api/credentials/delete",
            JsonSerializer.Serialize(new { id = "existing", revision = state.Revision, vaultRevision }), api: api));
        foreach (var (id, mode) in new[] { ("fresh", "create"), ("existing", "update") })
        {
            CheckConflict(await SendAsync("/api/credentials", JsonSerializer.Serialize(new
            {
                id, mode, userName = "stale", password = "synthetic-secret", revision = state.Revision, vaultRevision
            }), api: api));
        }
        Assert.Equal("existing", Assert.Single(manager.GetState().Credentials));
        Assert.Equal("original", local.Vault.ReadGenericCredential("existing").UserName);

        manager.SetCredential("MISSING", "referenced", "synthetic-value");
        var current = manager.GetState();
        var blocked = await SendAsync("/api/credentials/delete", JsonSerializer.Serialize(new
        {
            id = "missing", revision = current.Revision, vaultRevision = current.VaultRevision
        }), api: api);
        CheckError(400, blocked);
        Assert.Contains("still referenced", Json(blocked).GetProperty("error").GetString());
        Assert.Equal(current.VaultRevision, local.File.Revision());
    }

    [Fact]
    public async Task WritesForwardOnlyValidatedFieldsAndRetainPasswordWhitespace()
    {
        await LoginAsync();
        using var cts = new CancellationTokenSource();
        var config = JsonSerializer.Serialize(new { config = V4Config.Empty(), revision = "r1" }, V4Config.JsonOptions);
        HttpResponse[] results = [
            await SendAsync("/api/config", config),
            await SendAsync("/api/credentials", Credentials),
            await SendAsync("/api/test", Target,
                c => c.RequestAborted = cts.Token)
        ];
        foreach (var result in results)
        {
            Assert.Equal(200, result.StatusCode);
            Assert.Equal("message", Assert.Single(Json(result).EnumerateObject()).Name);
            Assert.DoesNotContain("synthetic-value", Body(result));
        }
        Assert.Equal("r1", _stub.Saved?.Revision);
        Assert.Equal(1, _stub.Saved?.Config.ConfigVersion);
        Assert.Equal(("sample", "sample-user", "  synthetic-value  "), _stub.Credential);
        Assert.Equal(("r1", "v1", CredentialMode.Update), _stub.WebWrite);
        Assert.Equal(("sample", "example", "r1", cts.Token), _stub.Tested);
        var delete = await SendAsync("/api/credentials/delete", """{"id":"sample","revision":"r2","vaultRevision":"v2"}""");
        Assert.Equal(200, delete.StatusCode);
        Assert.Equal("message", Assert.Single(Json(delete).EnumerateObject()).Name);
        Assert.DoesNotContain("synthetic-value", Body(delete));
        Assert.Equal(("r2", "v2", CredentialMode.Delete), _stub.WebWrite);
        Assert.Equal("sample", _stub.Removed);
    }

    [Theory]
    [InlineData("/api/config", """{"config":{"configVersion":1,"connections":{},"password":"hidden"},"revision":"r1"}""")]
    [InlineData("/api/config", """{"config":{"configVersion":1,"connections":{}}}""")]
    [InlineData("/api/config", """{"config":null,"revision":"r1"}""")]
    [InlineData("/api/credentials", """{"id":"a","id":"b","userName":"name","password":"hidden","mode":"update","revision":"r1","vaultRevision":"v1"}""")]
    [InlineData("/api/credentials", """{"id":"a","userName":"name","password":null,"mode":"update","revision":"r1","vaultRevision":"v1"}""")]
    [InlineData("/api/credentials", """{"id":"a","userName":"name","password":"hidden","mode":"create","vaultRevision":"v1"}""")]
    [InlineData("/api/credentials", """{"id":"a","userName":"name","password":"hidden","mode":"update","revision":" ","vaultRevision":"v1"}""")]
    [InlineData("/api/credentials", """{"id":"a","userName":"name","password":"hidden","revision":"r1","vaultRevision":"v1"}""")]
    [InlineData("/api/credentials", """{"id":"a","userName":"name","password":"hidden","mode":"upsert","revision":"r1","vaultRevision":"v1"}""")]
    [InlineData("/api/credentials", """{"id":"a","userName":"name","password":"hidden","mode":"Create","revision":"r1","vaultRevision":"v1"}""")]
    [InlineData("/api/credentials/delete", """{"Id":"a","revision":"r1","vaultRevision":"v1"}""")]
    [InlineData("/api/credentials/delete", """{"id":"","revision":"r1","vaultRevision":"v1"}""")]
    [InlineData("/api/credentials", """{"id":"a","userName":"name","password":"hidden","mode":"create","revision":"r1"}""")]
    [InlineData("/api/credentials", """{"id":"a","userName":"name","password":"hidden","mode":"update","revision":"r1","vaultRevision":" "}""")]
    [InlineData("/api/credentials/delete", """{"id":"a","revision":"r1"}""")]
    [InlineData("/api/credentials/delete", """{"id":"a","vaultRevision":"v1"}""")]
    [InlineData("/api/credentials/delete", """{"id":"a","revision":" ","vaultRevision":"v1"}""")]
    [InlineData("/api/credentials/delete", """{"id":"a","revision":"r1","vaultRevision":""}""")]
    [InlineData("/api/test", """{"connection":"a","database":"b","revision":"r1","server":"hidden"}""")]
    [InlineData("/api/test", """{"connection":"a","database":"b","revision":"r1","password":"hidden"}""")]
    [InlineData("/api/test", """{"connection":"a","database":"b"}""")]
    [InlineData("/api/test", """{"connection":"a","database":"b","revision":""}""")]
    [InlineData("/api/test", "null")]
    [InlineData("/api/test", "{")]
    public async Task InvalidBodiesFailClosedWithoutEchoingInput(string path, string body)
    {
        await LoginAsync();
        var result = await SendAsync(path, body);
        CheckError(400, result);
        Assert.DoesNotContain("hidden", Body(result));
        Assert.Null(_stub.Saved);
        Assert.Null(_stub.Credential);
        Assert.Null(_stub.Removed);
        Assert.Null(_stub.Tested);
    }

    [Fact]
    public async Task EnforcesBodyLimitsMethodMediaTypeAndEndpointAllowlist()
    {
        await LoginAsync();
        CheckError(413, await SendAsync("/api/credentials", Credentials, c => c.Request.ContentLength = 50_000));
        CheckError(415, await SendAsync("/api/credentials", Credentials, c => c.Request.ContentType = "text/plain"));
        CheckError(415, await SendAsync("/api/credentials", Credentials, c => c.Request.Headers.ContentEncoding = "gzip"));
        CheckError(405, await SendAsync("/api/credentials/delete"));
        CheckError(405, await SendAsync("/api/state", "{}"));
        CheckError(400, await SendAsync("/api/state", change: c => c.Request.QueryString = new("?token=hidden")));
        CheckError(404, await SendAsync("/api/credentials/import", "{}"));
        CheckError(404, await SendAsync("/mcp"));
        CheckError(404, await SendAsync("/../sample.json"));
        Assert.Null(_stub.Credential);
        Assert.Equal(0, _stub.Reads);
    }

    [Fact]
    public async Task ConnectionTestReportsTheSafeReasonWithoutDriverText()
    {
        await LoginAsync();
        var failure = SqlConnectionFailure.Create([18456], new Exception("synthetic-private-detail"));
        var api = new LocalWebApi(_stub.Actions with
        {
            TestAsync = (_, _, _, _) => throw failure
        }, _session, _clock);
        var result = await SendAsync("/api/test", Target, api: api);
        CheckError(400, result);
        var message = Json(result).GetProperty("error").GetString();
        Assert.Contains("18456", message);
        Assert.Contains("拒绝登录", message);
        Assert.DoesNotContain("VPN", message);
        Assert.DoesNotContain("synthetic-private-detail", Body(result));
    }

    [Fact]
    public async Task OnlySafeManagementMessagesAreExposed()
    {
        await LoginAsync();
        LocalWebApi Failing(Exception ex) => new(_stub.Actions with
        {
            ChangeWebCredential = (_, _, _, _, _) => throw ex
        }, _session, _clock);

        var safe = new SqlMcpException("TEST", "safe message", "synthetic-value", "private hint");
        var result = await SendAsync("/api/credentials", Credentials, api: Failing(safe));
        CheckError(400, result);
        Assert.Equal("safe message", Json(result).GetProperty("error").GetString());
        const string hint = "Check the vault and its original key before restoring from a trusted backup.";
        var damaged = new SqlMcpException(ErrorCodes.CredentialReadFailed,
            "The credential vault is damaged, unsupported or could not be authenticated.", "synthetic-value", hint);
        var recovery = await SendAsync("/api/credentials", Credentials, api: Failing(damaged));
        CheckError(400, recovery);
        Assert.Contains(hint, Json(recovery).GetProperty("error").GetString());
        Assert.DoesNotContain("synthetic-value", Body(recovery));

        var failure = new InvalidOperationException("synthetic-value");
        var failed = await SendAsync("/api/credentials", Credentials, api: Failing(failure));
        CheckError(500, failed);
        Assert.DoesNotContain("synthetic-value", Body(failed));
    }

    [Fact]
    public async Task ModuleImportsPreserveTheOriginalPageAndApiBudget()
    {
        await LoginAsync();
        // One exchange and 44 loads at four original requests per load leave three requests.
        for (var load = 0; load < 44; load++)
        {
            foreach (var path in LocalWebApi.Assets.Keys)
                Assert.Equal(200, (await SendAsync(path)).StatusCode);
            Assert.Equal(200, (await SendAsync("/api/state")).StatusCode);
        }
        CheckError(404, await SendAsync("/unknown.mjs"));
        CheckError(404, await SendAsync("/management.mjs", "{}"));
        Assert.Equal(200, (await SendAsync("/api/state")).StatusCode);
        CheckError(429, await SendAsync("/api/state"));
    }

    [Fact]
    public async Task ModuleRequestsAreBoundedIndependentlyOfAuthenticatedCalls()
    {
        await LoginAsync();
        var modules = LocalWebApi.Assets.Keys.Where(path => path.EndsWith(".mjs", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(modules);
        for (var load = 0; load < 60; load++)
            foreach (var path in modules)
                Assert.Equal(200, (await SendAsync(path)).StatusCode);
        CheckError(429, await SendAsync(modules[0]));
        Assert.Equal(200, (await SendAsync("/api/state")).StatusCode);
        _clock.Ticks += TimeSpan.FromMinutes(1).Ticks;
        Assert.Equal(200, (await SendAsync(modules[0])).StatusCode);
    }

    [Fact]
    public async Task RateLimitsResetWithoutSleepingOrBlockingAuthenticatedReads()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            CheckError(401, await SendAsync("/api/session", """{"token":"bad"}"""));
        }
        var denied = await SendAsync("/api/session", """{"token":"bad"}""");
        CheckError(429, denied);
        Assert.True(denied.Headers.ContainsKey("Retry-After"));
        _clock.Ticks += TimeSpan.FromMinutes(1).Ticks;
        await LoginAsync();
        for (var test = 0; test < 12; test++)
        {
            Assert.Equal(200, (await SendAsync("/api/test", Target)).StatusCode);
        }
        CheckError(429, await SendAsync("/api/test", Target));
        Assert.Equal(200, (await SendAsync("/api/state")).StatusCode);
    }

    [Fact]
    public void WebResourcesAndExactAssetAllowlistMatchInBothDirections()
    {
        var resources = typeof(LocalWebApi).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("Web.", StringComparison.Ordinal));
        var expected = LocalWebApi.Assets.Keys.Select(path => "Web." + path[1..]);
        Assert.Equal(expected.Order(StringComparer.Ordinal), resources.Order(StringComparer.Ordinal));
        Assert.Contains("/app.js", LocalWebApi.Assets.Keys);
        Assert.Contains("/management.mjs", LocalWebApi.Assets.Keys);
    }

    public static IEnumerable<object[]> AssetPaths =>
        LocalWebApi.Assets.Keys.Append("/").Select(path => new object[] { path });

    [Theory]
    [MemberData(nameof(AssetPaths))]
    public async Task EmbeddedAssetsHaveStrictHeadersAndNoSecrets(string path)
    {
        var file = path == "/" ? "index.html" : path[1..];
        var mediaType = Path.GetExtension(file) switch
        {
            ".html" => "text/html",
            ".css" => "text/css",
            ".js" or ".mjs" => "text/javascript",
            _ => throw new InvalidOperationException("Unexpected web asset type.")
        };
        var response = await SendAsync(path);
        Assert.Equal(200, response.StatusCode);
        Assert.Equal($"{mediaType}; charset=utf-8", response.ContentType);
        Assert.Equal("no-store", response.Headers.CacheControl);
        Assert.Equal("no-referrer", response.Headers["Referrer-Policy"]);
        Assert.Equal("nosniff", response.Headers.XContentTypeOptions);
        Assert.Equal("DENY", response.Headers.XFrameOptions);
        Assert.Equal("same-origin", response.Headers["Cross-Origin-Opener-Policy"]);
        Assert.Equal("same-origin", response.Headers["Cross-Origin-Resource-Policy"]);
        Assert.Equal("camera=(), microphone=(), geolocation=()", response.Headers["Permissions-Policy"]);
        Assert.Equal("default-src 'none'; script-src 'self'; style-src 'self'; " +
            "connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
            response.Headers.ContentSecurityPolicy.ToString());
        Assert.False(response.Headers.ContainsKey("Access-Control-Allow-Origin"));
        await using var resource = typeof(LocalWebApi).Assembly.GetManifestResourceStream("Web." + file);
        Assert.NotNull(resource);
        Assert.Equal(resource.Length, response.ContentLength);
        using var expected = new MemoryStream();
        await resource.CopyToAsync(expected);
        Assert.Equal(expected.ToArray(), ((MemoryStream)response.Body).ToArray());
        Assert.NotEmpty(Body(response));
        Assert.DoesNotContain(_session.EntryToken!, Body(response));
        Assert.Equal(0, _stub.Reads);
    }

    [Theory]
    [MemberData(nameof(AssetPaths))]
    public async Task AssetsOnlyAcceptLocalGetWithoutQuery(string path)
    {
        CheckError(404, await SendAsync(path, "{}"));
        CheckError(404, await SendAsync(path, change: c => c.Request.Method = "HEAD"));
        CheckError(400, await SendAsync(path, change: c => c.Request.QueryString = new("?v=1")));
        CheckError(403, await SendAsync(path, change: c => c.Request.Headers.Origin = "null"));
        Assert.Equal(0, _stub.Reads);
    }

    [Theory]
    [InlineData("/unknown.mjs")]
    [InlineData("/MODEL.mjs")]
    [InlineData("/Web.model.mjs")]
    [InlineData("/nested/model.mjs")]
    [InlineData("//model.mjs")]
    [InlineData("/model.mjs/")]
    [InlineData("/model.mjs.map")]
    public async Task UnlistedAssetNamesAndAliasesReturnNotFound(string path)
    {
        CheckError(404, await SendAsync(path));
        Assert.Equal(0, _stub.Reads);
    }
}
