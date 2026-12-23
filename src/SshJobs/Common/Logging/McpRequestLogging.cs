using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SshJobs.Features.Diagnostics;

namespace SshJobs.Common.Logging;

/// <summary>
/// Логирует каждый MCP-запрос: на входе — JSON-RPC-метод и имя инструмента, на выходе — статус
/// и время. Нужно, чтобы в консоли сервиса в реальном времени было видно, что он жив и его вызывают.
/// Тело запроса не пишем (в нём могут быть команды и секреты) — только метод и имя инструмента.
/// </summary>
public static class McpRequestLogging
{
    private const string Category = "SshJobs.McpRequests";

    public static IApplicationBuilder UseMcpRequestLogging(this IApplicationBuilder app)
        => app.Use(async (ctx, next) =>
        {
            if (!ctx.Request.Path.StartsWithSegments("/mcp"))
            {
                await next();
                return;
            }

            var log = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(Category);
            var diag = ctx.RequestServices.GetRequiredService<ServerDiagnostics>();
            var tracker = ctx.RequestServices.GetService<McpConnectionTracker>();
            var state = tracker?.Find(ctx.Connection.Id);
            var http = ctx.Request.Method;
            var trace = ctx.TraceIdentifier;
            var remote = state?.RemoteEndPoint ?? FormatRemote(ctx.Connection);

            RpcInfo info;
            try
            {
                info = await ReadRpcAsync(ctx.Request);
            }
            catch (Exception ex)
            {
                // Клиент оборвал соединение, не дочитав тело (бывает при сне/закрытии студии).
                state?.AbortRequest($"{ex.GetType().Name}: {ex.Message}");
                log.LogWarning(
                    "MCP xx {Http} [{Trace}] from {Remote} request body was not read: {Error}: {Message}",
                    http,
                    trace,
                    remote,
                    ex.GetType().Name,
                    ex.Message);
                throw;
            }

            var started = Stopwatch.GetTimestamp();
            var name = info.Method ?? http;

            state?.NoteMcpRequest(name, info.Tool);
            diag.Begin(name, info.Tool, http, trace);
            log.LogInformation(
                "MCP -> {Method}{Tool} {Http} [{Trace}] from {Remote}{Client}",
                name,
                FormatTool(info.Tool),
                http,
                trace,
                remote,
                FormatClient(info));

            try
            {
                await next();
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (ctx.RequestAborted.IsCancellationRequested)
                {
                    Aborted(log, diag, state, name, info.Tool, http, trace, remote, elapsed);
                }
                else
                {
                    state?.FinishRequest(ctx.Response.StatusCode);
                    log.LogInformation(
                        "MCP <- {Method}{Tool} {Http} [{Trace}] {Status} {Elapsed:0} ms",
                        name,
                        FormatTool(info.Tool),
                        http,
                        trace,
                        ctx.Response.StatusCode,
                        elapsed);
                    diag.Finish(name, info.Tool, http, trace, ctx.Response.StatusCode, elapsed, aborted: false);
                }
            }
            catch (OperationCanceledException ex) when (ctx.RequestAborted.IsCancellationRequested)
            {
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                Aborted(log, diag, state, name, info.Tool, http, trace, remote, elapsed, ex);
                throw;
            }
            catch (Exception ex)
            {
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                log.LogError(
                    ex,
                    "MCP !! {Method}{Tool} {Http} [{Trace}] from {Remote} after {Elapsed:0} ms",
                    name,
                    FormatTool(info.Tool),
                    http,
                    trace,
                    remote,
                    elapsed);
                diag.Finish(name, info.Tool, http, trace, 500, elapsed, aborted: false);
                throw;
            }
        });

    /// <summary>
    /// Клиент оборвал запрос (частое следствие сна/закрытия студии): в обычном логе
    /// такой запрос выглядел бы как «MCP -> без ответа». Помечаем отдельно.
    /// </summary>
    private static void Aborted(
        ILogger log,
        ServerDiagnostics diag,
        McpConnectionState? state,
        string name,
        string? tool,
        string http,
        string trace,
        string remote,
        double elapsed,
        Exception? exception = null)
    {
        var reason = exception is null
            ? "client disconnected"
            : $"client disconnected ({exception.GetType().Name}: {exception.Message})";
        state?.AbortRequest(reason);
        log.LogWarning(
            "MCP xx {Method}{Tool} {Http} [{Trace}] from {Remote} aborted after {Elapsed:0} ms: {Reason}",
            name,
            FormatTool(tool),
            http,
            trace,
            remote,
            elapsed,
            reason);
        diag.Finish(name, tool, http, trace, 499, elapsed, aborted: true);
    }

    private static string FormatTool(string? tool) => tool is null ? string.Empty : $" ({tool})";

    private static string FormatClient(RpcInfo info)
    {
        if (info.Client is null && info.Protocol is null)
        {
            return string.Empty;
        }

        var parts = new List<string>(2);
        if (info.Client is not null)
        {
            parts.Add($"client {info.Client}");
        }

        if (info.Protocol is not null)
        {
            parts.Add($"protocol {info.Protocol}");
        }

        return $" ({string.Join(", ", parts)})";
    }

    private static string FormatRemote(ConnectionInfo connection)
    {
        if (connection.RemoteIpAddress is null)
        {
            return "?";
        }

        var address = connection.RemoteIpAddress.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{connection.RemoteIpAddress}]"
            : connection.RemoteIpAddress.ToString();
        return connection.RemotePort is > 0 ? $"{address}:{connection.RemotePort}" : address;
    }

    private sealed record RpcInfo(string? Method, string? Tool, string? Client, string? Protocol);

    private static async Task<RpcInfo> ReadRpcAsync(HttpRequest request)
    {
        // GET /mcp — это SSE-поток без тела; читать нечего.
        if (!HttpMethods.IsPost(request.Method))
        {
            return new RpcInfo(null, null, null, null);
        }

        request.EnableBuffering();
        using var reader = new StreamReader(
            request.Body,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096,
            leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        request.Body.Position = 0;

        if (string.IsNullOrWhiteSpace(body))
        {
            return new RpcInfo(null, null, null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            // JSON-RPC batch: массив запросов.
            if (root.ValueKind == JsonValueKind.Array)
            {
                var methods = root.EnumerateArray()
                    .Select(e => e.TryGetProperty("method", out var m) ? m.GetString() : null)
                    .Where(m => !string.IsNullOrEmpty(m))
                    .ToArray();
                return new RpcInfo(methods.Length == 0 ? null : string.Join(", ", methods), null, null, null);
            }

            var method = root.TryGetProperty("method", out var methodProp) ? methodProp.GetString() : null;

            string? tool = null;
            string? client = null;
            string? protocol = null;
            if (root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object)
            {
                if (p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                {
                    tool = n.GetString();
                }

                // initialize несёт версию клиента и протокола — по ним видно, кто подключился.
                if (method == "initialize")
                {
                    if (p.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String)
                    {
                        protocol = pv.GetString();
                    }

                    if (p.TryGetProperty("clientInfo", out var ci) && ci.ValueKind == JsonValueKind.Object)
                    {
                        var name = ci.TryGetProperty("name", out var cn) && cn.ValueKind == JsonValueKind.String
                            ? cn.GetString()
                            : null;
                        var version = ci.TryGetProperty("version", out var cv) && cv.ValueKind == JsonValueKind.String
                            ? cv.GetString()
                            : null;
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            client = string.IsNullOrWhiteSpace(version) ? name : $"{name} {version}";
                        }
                    }
                }
            }

            return new RpcInfo(method, tool, client, protocol);
        }
        catch (JsonException)
        {
            // Не JSON — пусть отвечает транспорт; в логе останется хотя бы HTTP-метод.
            return new RpcInfo(null, null, null, null);
        }
    }
}
