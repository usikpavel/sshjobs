using System.Diagnostics;
using System.Reflection;

namespace SshJobs.Features.Diagnostics;

/// <summary>
/// Состояние процесса и последних MCP-запросов для /health. Нужно, чтобы после обрыва
/// (например, после сна) можно было отличить перезапуск сервиса от зависшего вызова:
/// pid/startedAt показывают, тот ли это процесс, а lastStarted/lastFinished — на чём он встал.
/// </summary>
public sealed class ServerDiagnostics
{
    private readonly object _gate = new();
    private long _active;
    private long _total;
    private McpCall? _lastStarted;
    private McpCall? _lastFinished;
    private McpCall? _lastAborted;

    public DateTimeOffset StartedAt { get; } = StartTime();
    public int Pid { get; } = Environment.ProcessId;
    public string Version { get; } = VersionText();
    public long UptimeSeconds => (long)Math.Max(0, (DateTimeOffset.UtcNow - StartedAt).TotalSeconds);
    public long ActiveRequests => Interlocked.Read(ref _active);
    public long TotalRequests => Interlocked.Read(ref _total);

    public McpCall? LastStarted { get { lock (_gate) { return _lastStarted; } } }
    public McpCall? LastFinished { get { lock (_gate) { return _lastFinished; } } }
    public McpCall? LastAborted { get { lock (_gate) { return _lastAborted; } } }

    public void Begin(string method, string? tool, string httpMethod, string traceId)
    {
        Interlocked.Increment(ref _active);
        Interlocked.Increment(ref _total);
        var call = new McpCall(method, tool, httpMethod, traceId, DateTimeOffset.UtcNow, null, null, false);
        lock (_gate)
        {
            _lastStarted = call;
        }
    }

    public void Finish(
        string method,
        string? tool,
        string httpMethod,
        string traceId,
        int? status,
        double elapsedMs,
        bool aborted)
    {
        var call = new McpCall(method, tool, httpMethod, traceId, DateTimeOffset.UtcNow, status, elapsedMs, aborted);
        lock (_gate)
        {
            _lastFinished = call;
            if (aborted)
            {
                _lastAborted = call;
            }
        }

        Interlocked.Decrement(ref _active);
    }

    private static DateTimeOffset StartTime()
    {
        try
        {
            return new DateTimeOffset(Process.GetCurrentProcess().StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch
        {
            return DateTimeOffset.UtcNow;
        }
    }

    private static string VersionText()
    {
        var assembly = typeof(ServerDiagnostics).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "unknown";
    }
}

/// <summary>Снимок одного MCP-запроса для /health.</summary>
public sealed record McpCall(
    string Method,
    string? Tool,
    string HttpMethod,
    string TraceId,
    DateTimeOffset At,
    int? Status,
    double? ElapsedMs,
    bool Aborted);
