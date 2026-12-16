using System.Net.Sockets;
using System.Text.Json;

namespace SshJobs.Features.Server;

/// <summary>
/// Разбор ошибки привязки порта: сервис сам выясняет, не работает ли уже другой экземпляр sshjobs,
/// и кто держит порт, если процесс чужой. Внешние процессы не запускаются — только /health
/// и таблицы ядра, поэтому проверка не задерживает старт.
/// </summary>
public static class PortConflict
{
    /// <summary>Ошибка привязки «адрес уже используется» (любой из двух loopback).</summary>
    public static bool IsAddressInUse(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse })
            {
                return true;
            }

            if (current is IOException
                && current.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Напечатать понятную причину и вернуть код выхода. Порт уже занят — это не ошибка сервиса:
    /// код 0 и для своего экземпляра, и для чужого процесса (чужой процесс не трогаем).
    /// </summary>
    public static async Task<int> ReportAsync(int port, ILogger log, CancellationToken ct)
    {
        var health = await ReadHealthAsync(port, ct);
        if (health is not null)
        {
            log.LogWarning(
                "sshjobs: already running on http://127.0.0.1:{Port}/ (pid {Pid}, startedAt {StartedAt}) — this instance exits",
                port,
                health.Pid,
                health.StartedAt);
            return 0;
        }

        var owner = PortOwner.Find(port);
        if (owner is not null)
        {
            log.LogWarning(
                "sshjobs: port {Port} is already in use by {Name} (pid {Pid}) — sshjobs was NOT started. Free the port or set SSHJOBS_PORT.",
                port,
                owner.Name,
                owner.Pid);
        }
        else
        {
            log.LogWarning(
                "sshjobs: port {Port} is already in use by another process — sshjobs was NOT started. Free the port or set SSHJOBS_PORT.",
                port);
        }

        return 0;
    }

    private static async Task<HealthInfo?> ReadHealthAsync(int port, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var response = await http.GetAsync($"http://127.0.0.1:{port}/health", ct);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = document.RootElement;

            // Ответ чужого HTTP-сервера не должен выглядеть как «наш»: sshjobs отдаёт status=ok и pid.
            if (!root.TryGetProperty("status", out var status) || status.GetString() != "ok")
            {
                return null;
            }

            if (!root.TryGetProperty("pid", out var pid) || !pid.TryGetInt32(out var pidValue))
            {
                return null;
            }

            var startedAt = root.TryGetProperty("startedAt", out var started) ? started.GetString() : null;
            return new HealthInfo(pidValue, startedAt);
        }
        catch
        {
            // Никто не отвечает или ответ не JSON — значит, порт держит не sshjobs.
            return null;
        }
    }

    private sealed record HealthInfo(int Pid, string? StartedAt);
}
