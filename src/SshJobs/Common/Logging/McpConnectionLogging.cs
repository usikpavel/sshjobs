using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace SshJobs.Common.Logging;

/// <summary>
/// Жизненный цикл HTTP-соединений локального сервера (MCP, /health, дашборд): открытие,
/// закрытие, число запросов на соединении, обрыв и исключения. Обычные соединения пишутся
/// на Debug — их видно при SSHJOBS_LOG_LEVEL=Debug; в обычном логе (Information) остаются
/// только подозрительные случаи: соединение закрыто без запроса, запрос оборван клиентом,
/// исключение. Так разбор обрыва не тонет в строках на каждый запрос.
/// </summary>
public static class McpConnectionLogging
{
    public const string Category = "SshJobs.McpConnections";

    /// <summary>
    /// Соединение без запроса короче этого порога — обычно предподключение браузера
    /// (Chromium/Edge открывает сокет под опрос дашборда и закрывает его без HTTP-запроса);
    /// пишем такое только на Debug. Дольше порога — вероятный таймаут заголовков.
    /// </summary>
    internal const double NoRequestWarningMs = 5000;

    public static void UseMcpConnectionLogging(this ListenOptions listen)
        => listen.Use(next => Create(next, () => listen.ApplicationServices));

    /// <summary>
    /// Считает HTTP-запросы на соединении (включая /health и дашборд), чтобы соединение без
    /// запроса не путать с соединением, где запросы были, но не к /mcp.
    /// </summary>
    public static IApplicationBuilder UseMcpConnectionRequests(this IApplicationBuilder app)
        => app.Use(async (ctx, next) =>
        {
            var tracker = ctx.RequestServices.GetService<McpConnectionTracker>();
            var state = tracker?.Find(ctx.Connection.Id);
            state?.BeginHttpRequest();
            try
            {
                await next();
            }
            finally
            {
                state?.FinishRequest(ctx.Response.StatusCode);
            }
        });

    internal static ConnectionDelegate Create(ConnectionDelegate next, Func<IServiceProvider?> services)
    {
        return async connection =>
        {
            var provider = services();
            var tracker = provider?.GetService<McpConnectionTracker>();
            var log = provider?.GetService<ILoggerFactory>()?.CreateLogger(Category);
            var state = tracker?.Start(connection);
            var started = Stopwatch.GetTimestamp();

            if (state is not null)
            {
                log?.LogDebug(
                    "MCP conn open [{Id}] {Remote} -> {Local}",
                    state.ConnectionId,
                    state.RemoteEndPoint,
                    state.LocalEndPoint);
            }

            Exception? error = null;
            try
            {
                await next(connection);
            }
            catch (Exception ex)
            {
                error = ex;
                throw;
            }
            finally
            {
                var snapshot = state?.Snapshot() ?? McpConnectionSnapshot.From(connection);
                if (state is not null)
                {
                    tracker!.Complete(state.ConnectionId);
                }

                LogClosed(log, snapshot, Stopwatch.GetElapsedTime(started).TotalMilliseconds, error);
            }
        };
    }

    internal static void LogClosed(ILogger? log, McpConnectionSnapshot snapshot, double elapsedMs, Exception? error)
    {
        if (log is null)
        {
            return;
        }

        if (error is not null)
        {
            log.LogWarning(
                error,
                "MCP conn [{Id}] {Remote} closed with {Error}: {Message} after {Elapsed:0} ms (requests={Requests}, aborted={Aborted})",
                snapshot.ConnectionId,
                snapshot.RemoteEndPoint,
                error.GetType().Name,
                error.Message,
                elapsedMs,
                snapshot.Requests,
                snapshot.Aborted);
            return;
        }

        if (snapshot.Requests == 0)
        {
            if (elapsedMs >= NoRequestWarningMs)
            {
                log.LogWarning(
                    "MCP conn [{Id}] {Remote} closed without a request after {Elapsed:0} ms (possible timeout)",
                    snapshot.ConnectionId,
                    snapshot.RemoteEndPoint,
                    elapsedMs);
            }
            else
            {
                log.LogDebug(
                    "MCP conn close [{Id}] {Remote} after {Elapsed:0} ms: no request",
                    snapshot.ConnectionId,
                    snapshot.RemoteEndPoint,
                    elapsedMs);
            }

            return;
        }

        if (snapshot.Aborted > 0)
        {
            log.LogWarning(
                "MCP conn [{Id}] {Remote} closed after {Elapsed:0} ms: {Aborted} of {Requests} request(s) aborted (last: {LastMethod}{LastTool}, {LastAbort})",
                snapshot.ConnectionId,
                snapshot.RemoteEndPoint,
                elapsedMs,
                snapshot.Aborted,
                snapshot.Requests,
                snapshot.LastMethod ?? "?",
                snapshot.LastTool is null ? string.Empty : $" ({snapshot.LastTool})",
                snapshot.LastAbort ?? "?");
            return;
        }

        log.LogDebug(
            "MCP conn close [{Id}] {Remote} after {Elapsed:0} ms: requests={Requests}, last={LastStatus} {LastMethod}{LastTool}",
            snapshot.ConnectionId,
            snapshot.RemoteEndPoint,
            elapsedMs,
            snapshot.Requests,
            snapshot.LastStatus?.ToString() ?? "-",
            snapshot.LastMethod ?? "?",
            snapshot.LastTool is null ? string.Empty : $" ({snapshot.LastTool})");
    }
}

/// <summary>Активные соединения по id: связывает Kestrel-middleware и HTTP-middleware запросов.</summary>
public sealed class McpConnectionTracker
{
    private readonly ConcurrentDictionary<string, McpConnectionState> _connections = new(StringComparer.Ordinal);

    public McpConnectionState Start(ConnectionContext connection)
    {
        var id = connection.Features.Get<IConnectionIdFeature>()?.ConnectionId ?? "?";
        var (local, remote) = EndPoints(connection);
        var state = new McpConnectionState(id, remote, local);
        _connections[id] = state;
        return state;
    }

    public McpConnectionState? Find(string connectionId)
        => _connections.TryGetValue(connectionId, out var state) ? state : null;

    public void Complete(string connectionId) => _connections.TryRemove(connectionId, out _);

    /// <summary>
    /// Адреса соединения. В Kestrel .NET 10 transport-middleware (до HttpConnectionMiddleware)
    /// отдаёт сокет через <see cref="IConnectionSocketFeature"/>, а <see cref="IConnectionEndPointFeature"/>
    /// может отсутствовать — берём сокет, а feature оставляем как запасной путь.
    /// </summary>
    internal static (string Local, string Remote) EndPoints(ConnectionContext connection)
    {
        var socket = connection.Features.Get<IConnectionSocketFeature>()?.Socket;
        if (socket is not null)
        {
            return (FormatEndpoint(socket.LocalEndPoint), FormatEndpoint(socket.RemoteEndPoint));
        }

        var endpoints = connection.Features.Get<IConnectionEndPointFeature>();
        return (FormatEndpoint(endpoints?.LocalEndPoint), FormatEndpoint(endpoints?.RemoteEndPoint));
    }

    public static string FormatEndpoint(EndPoint? endpoint) => endpoint?.ToString() ?? "?";
}

/// <summary>Состояние одного соединения: сколько запросов прошло, были ли обрывы и последний запрос.</summary>
public sealed class McpConnectionState
{
    private readonly object _gate = new();
    private int _requests;
    private int _aborted;
    private string? _lastMethod;
    private string? _lastTool;
    private int? _lastStatus;
    private string? _lastAbort;

    public McpConnectionState(string connectionId, string remoteEndPoint, string localEndPoint)
    {
        ConnectionId = connectionId;
        RemoteEndPoint = remoteEndPoint;
        LocalEndPoint = localEndPoint;
    }

    public string ConnectionId { get; }
    public string RemoteEndPoint { get; }
    public string LocalEndPoint { get; }

    public void BeginHttpRequest() => Interlocked.Increment(ref _requests);

    public void NoteMcpRequest(string method, string? tool)
    {
        lock (_gate)
        {
            _lastMethod = method;
            _lastTool = tool;
        }
    }

    public void FinishRequest(int status)
    {
        lock (_gate)
        {
            _lastStatus = status;
        }
    }

    public void AbortRequest(string? reason)
    {
        Interlocked.Increment(ref _aborted);
        lock (_gate)
        {
            _lastAbort = reason;
        }
    }

    public McpConnectionSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new McpConnectionSnapshot(
                ConnectionId,
                RemoteEndPoint,
                LocalEndPoint,
                Volatile.Read(ref _requests),
                Volatile.Read(ref _aborted),
                _lastMethod,
                _lastTool,
                _lastStatus,
                _lastAbort);
        }
    }
}

public sealed record McpConnectionSnapshot(
    string ConnectionId,
    string RemoteEndPoint,
    string LocalEndPoint,
    int Requests,
    int Aborted,
    string? LastMethod,
    string? LastTool,
    int? LastStatus,
    string? LastAbort)
{
    public static McpConnectionSnapshot From(ConnectionContext connection)
    {
        var id = connection.Features.Get<IConnectionIdFeature>()?.ConnectionId ?? "?";
        var (local, remote) = McpConnectionTracker.EndPoints(connection);
        return new McpConnectionSnapshot(
            id,
            remote,
            local,
            0,
            0,
            null,
            null,
            null,
            null);
    }
}
