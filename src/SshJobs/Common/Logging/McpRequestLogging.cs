using System.Diagnostics;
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
            var http = ctx.Request.Method;
            var trace = ctx.TraceIdentifier;

            string? method;
            string? tool;
            try
            {
                (method, tool) = await ReadRpcAsync(ctx.Request);
            }
            catch (Exception ex)
            {
                // Клиент оборвал соединение, не дочитав тело (бывает при сне/закрытии студии).
                log.LogWarning(
                    "MCP xx {Http} [{Trace}] request body was not read: {Error}: {Message}",
                    http,
                    trace,
                    ex.GetType().Name,
                    ex.Message);
                throw;
            }

            var started = Stopwatch.GetTimestamp();
            var name = method ?? http;

            diag.Begin(name, tool, http, trace);
            log.LogInformation("MCP -> {Method}{Tool} {Http} [{Trace}]", name, FormatTool(tool), http, trace);

            try
            {
                await next();
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (ctx.RequestAborted.IsCancellationRequested)
                {
                    Aborted(log, diag, name, tool, http, trace, elapsed);
                }
                else
                {
                    log.LogInformation(
                        "MCP <- {Method}{Tool} {Http} [{Trace}] {Status} {Elapsed:0} ms",
                        name,
                        FormatTool(tool),
                        http,
                        trace,
                        ctx.Response.StatusCode,
                        elapsed);
                    diag.Finish(name, tool, http, trace, ctx.Response.StatusCode, elapsed, aborted: false);
                }
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                Aborted(log, diag, name, tool, http, trace, elapsed);
                throw;
            }
            catch (Exception ex)
            {
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                log.LogError(
                    ex,
                    "MCP !! {Method}{Tool} {Http} [{Trace}] after {Elapsed:0} ms",
                    name,
                    FormatTool(tool),
                    http,
                    trace,
                    elapsed);
                diag.Finish(name, tool, http, trace, 500, elapsed, aborted: false);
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
        string name,
        string? tool,
        string http,
        string trace,
        double elapsed)
    {
        log.LogWarning(
            "MCP xx {Method}{Tool} {Http} [{Trace}] aborted (client disconnected) after {Elapsed:0} ms",
            name,
            FormatTool(tool),
            http,
            trace,
            elapsed);
        diag.Finish(name, tool, http, trace, 499, elapsed, aborted: true);
    }

    private static string FormatTool(string? tool) => tool is null ? string.Empty : $" ({tool})";

    private static async Task<(string? Method, string? Tool)> ReadRpcAsync(HttpRequest request)
    {
        // GET /mcp — это SSE-поток без тела; читать нечего.
        if (!HttpMethods.IsPost(request.Method))
        {
            return (null, null);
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
            return (null, null);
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
                return (methods.Length == 0 ? null : string.Join(", ", methods), null);
            }

            var method = root.TryGetProperty("method", out var methodProp) ? methodProp.GetString() : null;

            string? tool = null;
            if (root.TryGetProperty("params", out var p)
                && p.ValueKind == JsonValueKind.Object
                && p.TryGetProperty("name", out var n)
                && n.ValueKind == JsonValueKind.String)
            {
                tool = n.GetString();
            }

            return (method, tool);
        }
        catch (JsonException)
        {
            // Не JSON — пусть отвечает транспорт; в логе останется хотя бы HTTP-метод.
            return (null, null);
        }
    }
}
