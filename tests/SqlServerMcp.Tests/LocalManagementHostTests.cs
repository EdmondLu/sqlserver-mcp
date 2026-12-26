using System.IO.Pipelines;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqlServerMcp.Management;

namespace SqlServerMcp.Tests;

public sealed class LocalManagementHostTests
{
    [Fact]
    public async Task EmptyHostHasNoFileConfigurationOrLogProvidersAndBindsOnlyLoopback()
    {
        var builder = LocalWebHost.CreateBuilder();
        Assert.DoesNotContain(builder.Configuration.Sources, source => source is FileConfigurationSource);
        Assert.Equal(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
            Path.TrimEndingDirectorySeparator(builder.Environment.ContentRootPath));

        Assert.Contains(builder.Services, descriptor => descriptor.ServiceType == typeof(IConnectionListenerFactory));
        var transport = new InMemoryTransport();
        builder.Services.RemoveAll<IConnectionListenerFactory>();
        builder.Services.AddSingleton<IConnectionListenerFactory>(transport);
        await using var app = builder.Build();
        var api = new LocalWebApi(new LocalManagementStub().Actions,
            new LocalSession(TimeProvider.System), TimeProvider.System);
        app.Run(api.HandleAsync);

        Assert.Empty(app.Services.GetServices<ILoggerProvider>());
        var options = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;
        Assert.False(options.AddServerHeader);
        Assert.Equal(LocalWebHost.MaxBodyBytes, options.Limits.MaxRequestBodySize);
        await app.StartAsync();
        try
        {
            Assert.Equal(new IPEndPoint(IPAddress.Loopback, 0), Assert.Single(transport.Requests));
            Assert.Equal("http://127.0.0.1:32123", Assert.Single(app.Urls));

            // Exercise the real HTTP parser and body-size feature. The entry
            // point has a lower limit than Kestrel's global configuration cap.
            var payload = new string(' ', 1025) + "{}";
            var response = await transport.RoundTripAsync(
                "POST /api/session HTTP/1.1\r\nHost: 127.0.0.1:32123\r\n" +
                "Origin: http://127.0.0.1:32123\r\nContent-Type: application/json\r\n" +
                "Connection: close\r\nTransfer-Encoding: chunked\r\n\r\n" +
                $"{payload.Length:x}\r\n{payload}\r\n0\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 413 ", response);
            Assert.Contains("application/json", response);
            Assert.DoesNotContain("Server:", response, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    // Exercise Kestrel's actual endpoint selection without opening a socket.
    private sealed class InMemoryTransport : IConnectionListenerFactory, IConnectionListener
    {
        private readonly Pipe _incoming = new();
        private readonly Pipe _outgoing = new();
        private bool _accepted;
        internal List<EndPoint> Requests { get; } = [];
        public EndPoint EndPoint { get; } = new IPEndPoint(IPAddress.Loopback, 32123);

        public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default)
        {
            Requests.Add(endpoint);
            return ValueTask.FromResult<IConnectionListener>(this);
        }

        public ValueTask<ConnectionContext?> AcceptAsync(CancellationToken cancellationToken = default)
        {
            if (_accepted) return ValueTask.FromResult<ConnectionContext?>(null);
            _accepted = true;
            return ValueTask.FromResult<ConnectionContext?>(new DefaultConnectionContext
            {
                LocalEndPoint = EndPoint,
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 32124),
                Transport = new DuplexPipe(_incoming.Reader, _outgoing.Writer)
            });
        }

        public async Task<string> RoundTripAsync(string request)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _incoming.Writer.WriteAsync(Encoding.ASCII.GetBytes(request), timeout.Token);
            using var reader = new StreamReader(_outgoing.Reader.AsStream());
            try
            {
                var text = new StringBuilder();
                while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } line)
                {
                    text.AppendLine(line);
                }
                return text.ToString();
            }
            finally
            {
                await _incoming.Writer.CompleteAsync();
            }
        }

        private sealed record DuplexPipe(PipeReader Input, PipeWriter Output) : IDuplexPipe;

        public ValueTask UnbindAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
