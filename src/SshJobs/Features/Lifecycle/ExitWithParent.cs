using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace SshJobs.Features.Lifecycle;

/// <summary>
/// Останавливает сервис, когда исчезает процесс-родитель (например, окно VS Code).
/// Нужно, чтобы сервис не жил дольше студии, из которой его запустили.
/// </summary>
public sealed class ExitWithParent : BackgroundService
{
    private readonly IHostApplicationLifetime _life;
    private readonly ILogger<ExitWithParent> _log;
    private readonly int _pid;
    private readonly string _name;
    private readonly bool _valid;

    public ExitWithParent(IHostApplicationLifetime life, ILogger<ExitWithParent> log, int pid)
    {
        _life = life;
        _log = log;
        _pid = pid;
        try
        {
            using var p = Process.GetProcessById(pid);
            _name = p.ProcessName;
            _valid = true;
        }
        catch
        {
            // Процесса уже нет или к нему нет доступа — следить не за чем, сервис не трогаем.
            _name = string.Empty;
            _valid = false;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!_valid)
        {
            _log.LogWarning(
                "sshjobs: parent {Pid} is not accessible — the service will not stop with the IDE",
                _pid);
            return;
        }

        _log.LogInformation("sshjobs: watching parent {Pid} ({Name})", _pid, _name);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var p = Process.GetProcessById(_pid);
                if (_name.Length > 0 && !string.Equals(p.ProcessName, _name, StringComparison.OrdinalIgnoreCase))
                {
                    _log.LogWarning(
                        "sshjobs: pid {Pid} was reused ({Expected} -> {Actual}) — stopping the service",
                        _pid,
                        _name,
                        p.ProcessName);
                    break; // pid переиспользован другим процессом
                }
            }
            catch (ArgumentException)
            {
                _log.LogWarning("sshjobs: parent {Pid} exited — stopping the service", _pid);
                break; // процесс-родитель завершился
            }
            catch
            {
                // прочие ошибки (доступ) не считаем поводом для остановки
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        _log.LogWarning("sshjobs: stopping the service together with parent {Pid}", _pid);
        _life.StopApplication();
    }
}
