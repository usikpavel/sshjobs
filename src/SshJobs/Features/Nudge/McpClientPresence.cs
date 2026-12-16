using System.Threading;

namespace SshJobs.Features.Nudge;

/// <summary>
/// Факт подключения MCP-клиента: первый запрос к /mcp. Нужен self-nudge, чтобы не трогать
/// конфиг клиента, если он уже подключился сам.
/// </summary>
public sealed class McpClientPresence
{
    private readonly TaskCompletionSource<bool> _seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _firstSeenTicks;

    public bool Seen => Volatile.Read(ref _firstSeenTicks) != 0;

    public DateTimeOffset? FirstSeenAt => Seen
        ? new DateTimeOffset(Interlocked.Read(ref _firstSeenTicks), TimeSpan.Zero)
        : null;

    public void MarkSeen()
    {
        var now = DateTimeOffset.UtcNow.UtcTicks;
        if (Interlocked.CompareExchange(ref _firstSeenTicks, now, 0) == 0)
        {
            _seen.TrySetResult(true);
        }
    }

    /// <summary>Ждёт первого запроса клиента; false — не дождались за отведённое время.</summary>
    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (Seen)
        {
            return true;
        }

        var completed = await Task.WhenAny(_seen.Task, Task.Delay(timeout, ct));
        return completed == _seen.Task;
    }

    /// <summary>Сколько прошло от старта сервера до первого запроса; null — клиента не было.</summary>
    public TimeSpan? ElapsedFrom(DateTimeOffset startedAt) => FirstSeenAt is { } at ? at - startedAt : null;
}
