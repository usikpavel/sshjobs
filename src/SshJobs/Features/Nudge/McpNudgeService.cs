using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SshJobs.Features.Server;

namespace SshJobs.Features.Nudge;

/// <summary>
/// Запускает self-nudge после открытия порта: клиент Comate не переподключается сам, если
/// попал в закрытый порт, поэтому при отсутствии запроса за 3 с сервис временно меняет URL
/// в .comate/mcp.json и возвращает файл после переподключения.
/// </summary>
public sealed class McpNudgeService(
    ServerOptions options,
    McpClientPresence presence,
    IHostApplicationLifetime life,
    ILogger<McpNudgeService> log) : BackgroundService
{
    internal static readonly TimeSpan WaitForClient = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan Hold = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = life.ApplicationStarted.Register(() => started.TrySetResult(true));

        try
        {
            await started.Task.WaitAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var startedAt = DateTimeOffset.UtcNow;
        var path = ResolvePath(options.McpConfigPath);

        try
        {
            await McpConfigNudge.RunAsync(presence, path, startedAt, WaitForClient, Hold, log, stoppingToken);
        }
        catch (Exception ex)
        {
            log.LogWarning("self-nudge: stopped: {Error}", ex.Message);
        }
    }

    internal static string ResolvePath(string? configured)
        => string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Directory.GetCurrentDirectory(), ".comate", "mcp.json")
            : Path.GetFullPath(configured);
}
