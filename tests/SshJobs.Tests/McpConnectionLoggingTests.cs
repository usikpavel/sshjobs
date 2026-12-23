using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SshJobs.Common.Logging;
using SshJobs.Features.Diagnostics;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

public sealed class McpConnectionLoggingTests
{
    private sealed class CaptureLogger : ILogger
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception), exception));
    }

    private sealed class CaptureLoggerFactory(ILogger logger) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => logger;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }

    private static (ServiceProvider Services, McpConnectionTracker Tracker, CaptureLogger Log) CreateServices()
    {
        var log = new CaptureLogger();
        var tracker = new McpConnectionTracker();
        var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(new CaptureLoggerFactory(log))
            .AddSingleton(tracker)
            .AddSingleton<ServerDiagnostics>()
            .BuildServiceProvider();
        return (services, tracker, log);
    }

    private static DefaultConnectionContext Connection(string id = "conn-1")
        => new(id)
        {
            LocalEndPoint = new IPEndPoint(IPAddress.Loopback, 10118),
            RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 54321),
        };

    [Test]
    public async Task Normal_connection_logs_open_and_close_at_debug_only()
    {
        var (services, tracker, log) = CreateServices();
        await using (services)
        {
            var connection = Connection();
            var middleware = McpConnectionLogging.Create(
                _ =>
                {
                    var state = tracker.Find(connection.ConnectionId);
                    state!.BeginHttpRequest();
                    state.NoteMcpRequest("tools/call", "ssh_exec");
                    state.FinishRequest(200);
                    return Task.CompletedTask;
                },
                () => services);

            await middleware(connection);

            await Assert.That(tracker.Find(connection.ConnectionId)).IsNull();
            await Assert.That(log.Entries.Any(e => e.Level >= LogLevel.Warning)).IsFalse();
            var debug = log.Entries.Where(e => e.Level == LogLevel.Debug).Select(e => e.Message).ToArray();
            await Assert.That(debug.Any(m => m.Contains("MCP conn open [conn-1]") && m.Contains("127.0.0.1:54321"))).IsTrue();
            await Assert.That(debug.Any(m => m.Contains("MCP conn close [conn-1]") && m.Contains("requests=1") && m.Contains("200"))).IsTrue();
        }
    }

    [Test]
    public async Task Quick_connection_without_request_is_debug_only()
    {
        var (services, tracker, log) = CreateServices();
        await using (services)
        {
            var middleware = McpConnectionLogging.Create(_ => Task.CompletedTask, () => services);

            await middleware(Connection());

            await Assert.That(log.Entries.Any(e => e.Level >= LogLevel.Warning)).IsFalse();
            await Assert.That(log.Entries.Any(e =>
                e.Level == LogLevel.Debug
                && e.Message.Contains("MCP conn close [conn-1]")
                && e.Message.Contains("127.0.0.1:54321")
                && e.Message.Contains("no request"))).IsTrue();
            await Assert.That(tracker.Find("conn-1")).IsNull();
        }
    }

    [Test]
    public async Task Long_connection_without_request_logs_warning_with_remote_endpoint()
    {
        var log = new CaptureLogger();
        var snapshot = new McpConnectionSnapshot(
            "conn-1", "127.0.0.1:54321", "127.0.0.1:10118", 0, 0, null, null, null, null);

        McpConnectionLogging.LogClosed(log, snapshot, McpConnectionLogging.NoRequestWarningMs, null);

        var warning = log.Entries.Single(e => e.Level == LogLevel.Warning);
        await Assert.That(warning.Message).Contains("closed without a request");
        await Assert.That(warning.Message).Contains("possible timeout");
        await Assert.That(warning.Message).Contains("[conn-1]");
        await Assert.That(warning.Message).Contains("127.0.0.1:54321");
    }

    [Test]
    public async Task Exception_in_pipeline_logs_warning_with_exception_and_rethrows()
    {
        var (services, tracker, log) = CreateServices();
        await using (services)
        {
            var middleware = McpConnectionLogging.Create(
                _ => throw new InvalidOperationException("boom"),
                () => services);

            Exception? caught = null;
            try
            {
                await middleware(Connection());
            }
            catch (Exception ex)
            {
                caught = ex;
            }

            await Assert.That(caught is InvalidOperationException).IsTrue();
            var warning = log.Entries.Single(e => e.Level == LogLevel.Warning);
            await Assert.That(warning.Message).Contains("closed with InvalidOperationException: boom");
            await Assert.That(warning.Exception is not null).IsTrue();
            await Assert.That(tracker.Find("conn-1")).IsNull();
        }
    }

    [Test]
    public async Task Aborted_request_logs_warning_with_reason()
    {
        var (services, tracker, log) = CreateServices();
        await using (services)
        {
            var connection = Connection();
            var middleware = McpConnectionLogging.Create(
                _ =>
                {
                    var state = tracker.Find(connection.ConnectionId)!;
                    state.BeginHttpRequest();
                    state.NoteMcpRequest("tools/call", "ssh_wait");
                    state.AbortRequest("client disconnected");
                    return Task.CompletedTask;
                },
                () => services);

            await middleware(connection);

            var warning = log.Entries.Single(e => e.Level == LogLevel.Warning);
            await Assert.That(warning.Message).Contains("1 of 1 request(s) aborted");
            await Assert.That(warning.Message).Contains("ssh_wait");
            await Assert.That(warning.Message).Contains("client disconnected");
        }
    }

    [Test]
    public async Task Formats_ipv6_endpoint_in_brackets()
    {
        await Assert.That(McpConnectionTracker.FormatEndpoint(new IPEndPoint(IPAddress.IPv6Loopback, 54321)))
            .IsEqualTo("[::1]:54321");
    }

    [Test]
    public async Task EndPoints_uses_socket_feature_when_endpoint_feature_is_absent()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var server = await listener.AcceptSocketAsync();

        var connection = new DefaultConnectionContext("socket-conn");
        connection.Features.Set<IConnectionSocketFeature>(new SocketFeature(server));

        var (local, remote) = McpConnectionTracker.EndPoints(connection);

        await Assert.That(local).IsEqualTo($"127.0.0.1:{port}");
        await Assert.That(remote).IsEqualTo(server.RemoteEndPoint!.ToString());
    }

    [Test]
    public async Task Non_mcp_requests_are_counted_on_connection()
    {
        var (services, tracker, _) = CreateServices();
        await using (services)
        {
            var connection = Connection();
            tracker.Start(connection);
            var ctx = new DefaultHttpContext { RequestServices = services };
            ctx.Connection.Id = connection.ConnectionId;
            ctx.Request.Path = "/health";

            var app = new ApplicationBuilder(services);
            app.UseMcpConnectionRequests();
            var pipeline = app.Build();

            await pipeline(ctx);

            await Assert.That(tracker.Find("conn-1")!.Snapshot().Requests).IsEqualTo(1);
        }
    }

    private sealed class SocketFeature(Socket socket) : IConnectionSocketFeature
    {
        public Socket Socket { get; } = socket;
    }

    [Test]
    public async Task Request_logging_reports_client_remote_and_abort()
    {
        var (services, tracker, log) = CreateServices();
        await using (services)
        {
            var connection = Connection();
            tracker.Start(connection);

            var body = Encoding.UTF8.GetBytes(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"clientInfo\":{\"name\":\"comate\",\"version\":\"1.0.0\"}}}");
            var ctx = new DefaultHttpContext
            {
                RequestServices = services,
                TraceIdentifier = "conn-1:00000001",
            };
            ctx.Connection.Id = "conn-1";
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Connection.RemotePort = 54321;
            ctx.Request.Method = "POST";
            ctx.Request.Path = "/mcp";
            ctx.Request.Body = new MemoryStream(body);

            var app = new ApplicationBuilder(services);
            app.UseMcpConnectionRequests();
            app.UseMcpRequestLogging();
            var pipeline = app.Build();

            await pipeline(ctx);

            var started = log.Entries.Single(e => e.Message.StartsWith("MCP -> initialize"));
            await Assert.That(started.Message).Contains("from 127.0.0.1:54321");
            await Assert.That(started.Message).Contains("(client comate 1.0.0, protocol 2025-06-18)");

            var state = tracker.Find("conn-1")!;
            await Assert.That(state.Snapshot().Requests).IsEqualTo(1);

            // Повторный запрос с отменённым RequestAborted: клиент ушёл — MCP xx с причиной.
            ctx.RequestAborted = new CancellationToken(canceled: true);
            ctx.Request.Body = new MemoryStream(body);
            await pipeline(ctx);

            var aborted = log.Entries.Last(e => e.Message.StartsWith("MCP xx"));
            await Assert.That(aborted.Level).IsEqualTo(LogLevel.Warning);
            await Assert.That(aborted.Message).Contains("from 127.0.0.1:54321");
            await Assert.That(aborted.Message).Contains("client disconnected");
            await Assert.That(state.Snapshot().Aborted).IsEqualTo(1);
        }
    }
}
