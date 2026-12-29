using System.Collections.Frozen;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Management;

internal sealed class LocalWebApi(LocalManagementActions service, LocalSession session, TimeProvider clock)
{
    private const string InvalidSession = "会话无效或已过期，请重新运行 manage。";
    private const int RequestsPerMinute = 180;
    private readonly LocalRequestLimit _requests = new(clock, RequestsPerMinute);
    // A page still fetches the original HTML, CSS and bootstrap. Budget one full set of
    // new imports for each possible page load without consuming any of the API window.
    private readonly LocalRequestLimit _moduleRequests = new(clock, RequestsPerMinute / 3 * Assets.Keys.Count(IsModule));
    private readonly LocalRequestLimit _exchanges = new(clock, 10);
    private readonly LocalRequestLimit _tests = new(clock, 12);

    internal async Task HandleAsync(HttpContext context)
    {
        SetHeaders(context.Response.Headers);
        try
        {
            await DispatchAsync(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Client disconnected. Do not turn cancellation into an error response.
        }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            var (status, error) = ex switch
            {
                BadHttpRequestException { StatusCode: 401 } => (401, InvalidSession),
                BadHttpRequestException { StatusCode: 413 } => (413, "请求内容过大。"),
                BadHttpRequestException { StatusCode: 415 } => (415, "请使用 UTF-8 编码的 application/json。"),
                BadHttpRequestException or JsonException => (400, "请求格式或字段无效。"),
                SqlMcpException { ErrorCode: ManagementConflict.Code } => (409, ManagementConflict.Message),
                SqlMcpException errorResponse => (400, ManagementError.Message(errorResponse)),
                _ => (500, "本机管理操作失败。")
            };
            await ErrorAsync(context, status, error);
        }
    }

    private async Task DispatchAsync(HttpContext context)
    {
        var request = context.Request;
        var path = request.Path.Value ?? string.Empty;
        var isApi = path.StartsWith("/api/", StringComparison.Ordinal);
        if (!IsLocalRequest(context, isApi))
        {
            await ErrorAsync(context, 403, "请使用终端提供的本机管理地址。");
            return;
        }
        if (request.QueryString.HasValue)
        {
            await ErrorAsync(context, 400, "管理地址不接受查询参数。");
            return;
        }
        var requests = request.Method == HttpMethods.Get && IsModule(path) && Assets.ContainsKey(path)
            ? _moduleRequests : _requests;
        if (!requests.TryAcquire() || (path == "/api/session" && !_exchanges.TryAcquire()))
        {
            await RateLimitedAsync(context);
            return;
        }
        if (!isApi)
        {
            await ServeAssetAsync(context, path);
            return;
        }
        if (path is not ("/api/session" or "/api/state" or "/api/config" or
            "/api/credentials" or "/api/credentials/delete" or "/api/test"))
        {
            await ErrorAsync(context, 404, "接口不存在。");
            return;
        }
        var method = path == "/api/state" ? HttpMethods.Get : HttpMethods.Post;
        if (request.Method != method)
        {
            context.Response.Headers.Allow = method;
            await ErrorAsync(context, 405, "请求方法不支持。");
            return;
        }

        // Cookies do not distinguish ports. Keep concurrent local instances
        // independent and scope the host-only cookie to the API.
        var cookieName = $"sqlserver_mcp_{context.Connection.LocalPort}";
        if (path == "/api/session")
        {
            await ExchangeAsync(context, cookieName);
            return;
        }

        var cookie = request.Cookies[cookieName];
        var csrf = session.GetCsrf(cookie);
        if (csrf is null)
        {
            await ErrorAsync(context, 401, InvalidSession);
            return;
        }
        if (path == "/api/state")
        {
            var state = service.GetState();
            await JsonAsync(context, new
            {
                state.Config, state.Builtins, state.Credentials, state.Revision, state.VaultRevision, csrf, state.Activation
            });
            return;
        }
        var header = request.Headers["X-CSRF-Token"];
        if (header.Count != 1 || !LocalSession.Matches(csrf, header[0]))
        {
            await ErrorAsync(context, 403, "安全校验失败，请刷新页面。");
            return;
        }

        await WriteAsync(context, path, cookie);
    }

    private static bool IsLocalRequest(HttpContext context, bool isApi)
    {
        var connection = context.Connection;
        var request = context.Request;
        var host = $"127.0.0.1:{connection.LocalPort}";
        if (connection.LocalPort <= 0 || !IPAddress.Loopback.Equals(connection.LocalIpAddress) ||
            !IPAddress.Loopback.Equals(connection.RemoteIpAddress) ||
            request.Scheme != "http" || request.Headers.Host != host)
        {
            return false;
        }

        // Browsers can omit Origin on same-origin GETs. Require an exact match
        // on every POST, including the one-time token exchange.
        var origin = request.Headers.Origin;
        if ((request.Method == HttpMethods.Post || origin.Count != 0) && origin != $"http://{host}")
        {
            return false;
        }

        var site = request.Headers["Sec-Fetch-Site"];
        return !isApi || site.Count == 0 || site == "same-origin";
    }

    private async Task ExchangeAsync(HttpContext context, string cookieName)
    {
        var input = await ReadAsync<SessionRequest>(context, 1024);
        if (!session.TryExchange(input.Token, out var cookie, out var csrf))
        {
            await ErrorAsync(context, 401, "链接无效、已使用或已过期，请重新运行 manage。");
            return;
        }
        context.Response.Cookies.Append(cookieName, cookie, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Path = "/api",
            IsEssential = true
        });
        await JsonAsync(context, new { csrf });
    }

    private async Task WriteAsync(HttpContext context, string path, string? cookie)
    {
        string message;
        switch (path)
        {
            case "/api/config":
                var save = await ReadCommandAsync<ConfigRequest>(LocalWebHost.MaxBodyBytes);
                if (save.Config is null || string.IsNullOrWhiteSpace(save.Revision))
                {
                    throw new JsonException();
                }
                service.SaveConfig(save.Config, save.Revision);
                message = "配置已保存。";
                break;
            case "/api/credentials":
                var set = await ReadCommandAsync<SetCredentialRequest>();
                var mode = set.Mode switch
                {
                    "create" => CredentialMode.Create,
                    "update" => CredentialMode.Update,
                    _ => throw new JsonException()
                };
                if (string.IsNullOrEmpty(set.Password)) throw new JsonException();
                service.ChangeWebCredential(Required(set.Id), mode, new WindowsCredential(Required(set.UserName), set.Password),
                    Required(set.Revision), Required(set.VaultRevision));
                message = "凭据已保存。";
                break;
            case "/api/credentials/delete":
                var delete = await ReadCommandAsync<CredentialRequest>();
                service.ChangeWebCredential(Required(delete.Id), CredentialMode.Delete, null,
                    Required(delete.Revision), Required(delete.VaultRevision));
                message = "凭据已移除。";
                break;
            case "/api/test":
                if (!_tests.TryAcquire())
                {
                    await RateLimitedAsync(context);
                    return;
                }
                var test = await ReadCommandAsync<TestRequest>();
                await service.TestAsync(Required(test.Connection), Required(test.Database),
                    Required(test.Revision), context.RequestAborted);
                message = "连接测试成功。";
                break;
            default:
                throw new InvalidOperationException();
        }
        await JsonAsync(context, new { message });

        async Task<T> ReadCommandAsync<T>(int limit = 16 * 1024) where T : class
        {
            var body = await ReadAsync<T>(context, limit);
            // A slow upload may have outlived the session since header validation.
            if (session.GetCsrf(cookie) is null)
            {
                throw new BadHttpRequestException(InvalidSession, 401);
            }
            return body;
        }
    }

    private static string Required(string? value) =>
        !string.IsNullOrWhiteSpace(value) ? value : throw new JsonException();

    private static async Task<T> ReadAsync<T>(HttpContext context, int limit) where T : class
    {
        var request = context.Request;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ||
            !string.Equals(type.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            (type.CharSet is not null && !string.Equals(type.CharSet.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase)) ||
            request.Headers.ContentEncoding.Count != 0)
        {
            throw new BadHttpRequestException("Expected UTF-8 JSON.", 415);
        }

        if (request.ContentLength > limit)
        {
            throw new BadHttpRequestException("Request too large.", 413);
        }
        // Also enforce the limit for chunked bodies with no Content-Length.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = limit;
        }
        var value = await JsonSerializer.DeserializeAsync<T>(request.Body, V4Config.JsonOptions, context.RequestAborted);
        context.RequestAborted.ThrowIfCancellationRequested();
        return value ?? throw new JsonException();
    }

    // Only these exact, same-origin paths are served. Derive both names from the
    // same flat filename, never from a request or a scan of the assembly.
    internal static readonly FrozenDictionary<string, (string Resource, string MediaType)> Assets =
        new[]
        {
            "index.html", "styles.css", "app.js",
            "management.mjs", "settings.mjs", "model.mjs", "session.mjs", "forms.mjs",
            "entries.mjs", "review.mjs", "connections.mjs", "profiles.mjs", "credentials.mjs", "preferences.mjs"
        }.ToFrozenDictionary(
            file => "/" + file,
            file => ("Web." + file, file switch
            {
                "index.html" => "text/html",
                "styles.css" => "text/css",
                _ => "text/javascript"
            }), StringComparer.Ordinal);

    private static bool IsModule(string path) => path.EndsWith(".mjs", StringComparison.Ordinal);

    private static async Task ServeAssetAsync(HttpContext context, string path)
    {
        if (context.Request.Method != HttpMethods.Get ||
            !Assets.TryGetValue(path == "/" ? "/index.html" : path, out var asset))
        {
            await ErrorAsync(context, 404, "资源不存在。");
            return;
        }

        await using var stream = typeof(LocalWebApi).Assembly.GetManifestResourceStream(asset.Resource)
            ?? throw new InvalidOperationException();
        context.Response.ContentType = $"{asset.MediaType}; charset=utf-8";
        context.Response.ContentLength = stream.Length;
        await stream.CopyToAsync(context.Response.Body, context.RequestAborted);
    }

    private static void SetHeaders(IHeaderDictionary headers)
    {
        headers.CacheControl = "no-store";
        headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; " +
            "connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    }

    private static Task RateLimitedAsync(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "60";
        return ErrorAsync(context, 429, "请求过于频繁，请稍后重试。");
    }

    private static Task ErrorAsync(HttpContext context, int status, string error)
    {
        context.Response.StatusCode = status;
        return JsonAsync(context, new { error });
    }

    private static Task JsonAsync<T>(HttpContext context, T body)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        return JsonSerializer.SerializeAsync(context.Response.Body, body, V4Config.JsonOptions, context.RequestAborted);
    }

    private sealed class SessionRequest
    {
        public required string Token { get; init; }
    }

    private sealed class ConfigRequest
    {
        public required V4Config Config { get; init; }
        public required string Revision { get; init; }
    }

    private sealed class SetCredentialRequest : CredentialRequest
    {
        public required string Mode { get; init; }
        public required string UserName { get; init; }
        public required string Password { get; init; }
    }

    private class CredentialRequest
    {
        public required string Id { get; init; }
        public required string Revision { get; init; }
        public required string VaultRevision { get; init; }
    }

    private sealed class TestRequest
    {
        public required string Revision { get; init; }
        public required string Connection { get; init; }
        public required string Database { get; init; }
    }
}
