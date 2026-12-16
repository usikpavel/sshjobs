using SshJobs.Features.Jobs;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

/// <summary>
/// Скрипт поиска по логу на Linux. Конвейер `grep | head` скрывал код возврата grep:
/// при отсутствии совпадений sentinel не печатался, и ssh_wait ложно срабатывал (задача 76.2).
/// </summary>
public sealed class LinuxJobsBackendTests
{
    [Test]
    public async Task Grep_Script_Limits_Matches_Without_Pipeline()
    {
        var script = LinuxJobsBackend.BuildGrepScript("/tmp/job", "error|reclaimed", 5, 0, ignoreCase: true);

        await Assert.That(script).Contains("-m 5");
        await Assert.That(script.Contains("| head")).IsFalse();
        await Assert.That(script).Contains(JobText.NoMatches);
    }

    [Test]
    public async Task Grep_Script_Keeps_Context_Flag()
    {
        var script = LinuxJobsBackend.BuildGrepScript("/tmp/job", "error", 3, 2, ignoreCase: false);

        await Assert.That(script).Contains("-C 2");
    }
}
