using SshJobs.Features.Ssh;

namespace SshJobs.Features.Jobs;

/// <summary>
/// Автоочистка реестра команд: при старте и далее по таймеру удаляет завершённые команды
/// старше <see cref="JobsConfig.RetentionHours"/>. Запущенные команды не трогает.
/// </summary>
public sealed class JobJanitor(JobStore jobs, JobsConfig cfg, ILogger<JobJanitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (cfg.RetentionHours <= 0)
        {
            log.LogInformation("janitor: автоочистка выключена (retentionHours = 0)");
            return;
        }

        var interval = TimeSpan.FromMinutes(Math.Max(1, cfg.CleanupIntervalMinutes));

        // Не мешаем старту сервиса.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = jobs.Cleanup(null, cfg.RetentionHours);
                if (r.Removed > 0)
                {
                    log.LogInformation("janitor: удалено команд {Removed}, оставлено {Kept}", r.Removed, r.Kept);
                }
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "janitor: не удалось почистить команды");
            }

            try
            {
                await Task.Delay(interval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
