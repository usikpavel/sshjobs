using SshJobs.Features.Jobs;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

/// <summary>
/// Живость команды определяется по `/proc`, а не через `kill -0`: команда может быть запущена
/// через sudo, тогда её процесс принадлежит `root`, и `kill -0` из-под обычного пользователя
/// возвращает `EPERM`. Именно из-за этого живая команда показывалась как `state=dead`
/// (23.10.2026, обновление Immich, задача 040).
/// </summary>
public sealed class JobProbeTests
{
    private const string Dir = "/var/tmp/sshjobs/20261023-015123-abcdef";

    [Test]
    public async Task AliveFunction_Does_Not_Use_Kill()
    {
        // kill -0 по чужому (root) процессу даёт EPERM и «убивает» живую команду в статусе.
        await Assert.That(JobProbe.AliveFunction.Contains("kill -0")).IsFalse();
    }

    [Test]
    public async Task AliveFunction_Checks_Proc_Cmdline_And_Keeps_Vars_Local()
    {
        await Assert.That(JobProbe.AliveFunction).Contains("/proc/$p");
        await Assert.That(JobProbe.AliveFunction).Contains("cmdline");
        // Без local функция затрёт `d`/`pid` вызывающего скрипта.
        await Assert.That(JobProbe.AliveFunction).Contains("local ");
    }

    [Test]
    public async Task Status_Script_Uses_Alive_Probe()
    {
        var script = JobStore.BuildStatusScript(Dir, digestLines: 20);

        await Assert.That(script).Contains(JobProbe.AliveCheck);
        await Assert.That(script.Contains("kill -0")).IsFalse();
    }

    [Test]
    public async Task List_Script_Uses_Alive_Probe()
    {
        var script = JobStore.BuildListScript("/var/tmp/sshjobs");

        await Assert.That(script).Contains(JobProbe.AliveCheck);
        await Assert.That(script.Contains("kill -0")).IsFalse();
    }

    [Test]
    public async Task Cleanup_Script_Uses_Alive_Probe()
    {
        // Иначе cleanup считал живую root-команду завершённой и удалял её каталог с логом.
        var script = JobStore.BuildCleanupScript("/var/tmp/sshjobs", limitMinutes: 1440);

        await Assert.That(script).Contains(JobProbe.AliveCheck);
        await Assert.That(script.Contains("kill -0")).IsFalse();
    }

    [Test]
    public async Task Remove_Script_Uses_Alive_Probe()
    {
        var script = JobStore.BuildRemoveScript("/var/tmp/sshjobs", ["20261023-015123-abcdef"]);

        await Assert.That(script).Contains(JobProbe.AliveCheck);
        await Assert.That(script.Contains("kill -0")).IsFalse();
    }

    /// <summary>
    /// Скрипты уходят в bash по ssh; `\r` (CRLF из рабочей копии на Windows) даёт
    /// `syntax error near unexpected token '$'{\r''` и валит все вызовы (23.10.2026, задача 042).
    /// </summary>
    [Test]
    public async Task Generated_Scripts_Have_Only_Lf()
    {
        string[] scripts =
        [
            JobProbe.AliveFunction,
            JobStore.BuildStatusScript(Dir, digestLines: 20),
            JobStore.BuildListScript("/var/tmp/sshjobs"),
            JobStore.BuildCleanupScript("/var/tmp/sshjobs", limitMinutes: 1440),
            JobStore.BuildRemoveScript("/var/tmp/sshjobs", ["20261023-015123-abcdef"]),
        ];

        foreach (var script in scripts)
        {
            await Assert.That(script.Contains('\r')).IsFalse();
        }
    }
}
