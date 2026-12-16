using SshJobs.Features.Jobs;
using SshJobs.Features.Mcp;
using SshJobs.Features.Ssh;

namespace SshJobs.Features.Diagnostics;

/// <summary>
/// Самопроверки sshjobs без MCP-клиента. Запускаются подкомандами CLI:
/// <c>selftest</c>, <c>selftest-jobs</c>, <c>selftest-logcap</c>, <c>selftest-cr</c>.
/// Команды выбираются по platform хоста: Linux — bash, Windows — PowerShell.
/// </summary>
public static class SelfTests
{
    /// <summary>Подключиться к машине и выполнить пару базовых команд.</summary>
    public static int Basic(JobsConfig cfg)
    {
        using var probe = new SshExecutor(cfg);
        var command = cfg.ResolveHost(null).IsWindows
            ? "hostname; $PSVersionTable.PSVersion.ToString(); whoami"
            : "hostname; uname -r; whoami; id -un";
        var result = probe.Run(null, command);
        Console.WriteLine(result.ToString());
        return result.ExitCode == 0 ? 0 : 1;
    }

    /// <summary>Сквозная проверка команд: start → status → tail → grep → wait → kill.</summary>
    public static int Jobs(JobsConfig cfg)
    {
        using var probe = new SshExecutor(cfg);
        var store = new JobStore(probe);
        var isWindows = cfg.ResolveHost(null).IsWindows;

        var startCommand = isWindows
            ? "1..5 | ForEach-Object { Write-Output ('строка ' + $_); Start-Sleep -Seconds 2 }"
            : "for i in 1 2 3 4 5; do echo \"строка $i\"; sleep 2; done";
        var job = store.Start(null, startCommand, name: "selftest");
        Console.WriteLine($"[start] {job.Id} state={job.State} pid={job.Pid}");

        var st = store.Status(null, job.Id, 5);
        Console.WriteLine($"[status] state={st.Info.State} pid={st.Info.Pid} log={st.Info.LogBytes} name={st.Info.Name}");

        Thread.Sleep(3000);
        var tail = store.Tail(null, job.Id, 0, 4096);
        Console.WriteLine($"[tail] {tail.From}..{tail.To}/{tail.Total} next={tail.To}\n{tail.Text.TrimEnd()}");

        Console.WriteLine($"[grep] {store.Grep(null, job.Id, "строка [12]", 5).TrimEnd()}");
        Console.WriteLine($"[head] {store.Head(null, job.Id, 2).Text.TrimEnd()}");

        var killed = store.Kill(null, job.Id, false);
        Console.WriteLine($"[kill] {killed}");
        Thread.Sleep(1500);
        var after = store.Status(null, job.Id, 5);
        Console.WriteLine($"[after-kill] state={after.Info.State} rc={after.Info.ExitCode}");

        // ssh_wait: короткая команда должна дождаться завершения сама.
        var tools = new JobTools(probe, store);
        var quickCommand = isWindows
            ? "Start-Sleep -Seconds 3; Write-Output 'готово'"
            : "sleep 3; echo готово";
        var quick = store.Start(null, quickCommand, name: "wait-test");
        Console.WriteLine($"[wait] {tools.Wait(quick.Id, 30, null).Split('\n')[0]}");

        if (isWindows)
        {
            Console.WriteLine("[sudo] Windows: sudo is not supported — skipped");
        }
        else
        {
            // sudo-команда: должна выполниться от root.
            var sudoJob = store.Start(null, "echo whoami=$(id -un)", name: "sudo-test", sudo: true);
            Thread.Sleep(2000);
            Console.WriteLine($"[sudo] state={store.Status(null, sudoJob.Id, 3).Info.State} rc={store.Status(null, sudoJob.Id, 3).Info.ExitCode}");
            Console.WriteLine($"[sudo-tail] {store.Status(null, sudoJob.Id, 3).Tail.TrimEnd()}");
        }

        Console.WriteLine("[jobs]");
        foreach (var j in store.List(null))
        {
            Console.WriteLine($"  {j.Id} {j.State} rc={j.ExitCode} log={j.LogBytes} {j.Name}");
        }

        return 0;
    }

    /// <summary>Проверка ограничения лога: болтливая команда (~30 МБ вывода) должна быть обрезана.</summary>
    public static int LogCap(JobsConfig cfg)
    {
        using var probe = new SshExecutor(cfg);
        var store = new JobStore(probe);
        var isWindows = cfg.ResolveHost(null).IsWindows;
        Console.WriteLine($"logMaxBytes={cfg.LogMaxBytes} (обрезаем до {cfg.LogMaxBytes / 2})");

        var loud = isWindows
            ? "Write-Output 'START'; 1..60000 | ForEach-Object { Write-Output ('x' * 200) }; Write-Output 'END'"
            : "echo START; yes \"$(head -c 200 /dev/zero | tr '\\0' 'x')\" | head -n 60000; echo END";
        var job = store.Start(null, loud, name: "logcap");
        Console.WriteLine($"[start] {job.Id}");

        for (var i = 0; i < 16; i++)
        {
            Thread.Sleep(2000);
            var d = store.Status(null, job.Id, 2);
            Console.WriteLine($"[{i * 2,2}s] state={d.Info.State.ToString().ToLowerInvariant()} logBytes={d.Info.LogBytes}");
            if (d.Info.State != JobState.Running)
            {
                break;
            }
        }

        var final = store.Status(null, job.Id, 0);
        Console.WriteLine($"[total] state={final.Info.State.ToString().ToLowerInvariant()} logBytes={final.Info.LogBytes}");
        Console.WriteLine("[log head] " + store.Head(null, job.Id, 2).Text.TrimEnd());
        var from = Math.Max(0, final.Info.LogBytes - 200);
        Console.WriteLine("[log tail]  " + store.Tail(null, job.Id, from, 400).Text.TrimEnd());
        Console.WriteLine("[marker]      " + store.Grep(null, job.Id, "log truncated", 1).TrimEnd());

        store.Kill(null, job.Id, false);
        return 0;
    }

    /// <summary>Проверка схлопывания '\r': на Linux — при записи, на Windows — при чтении.</summary>
    public static int Cr(JobsConfig cfg)
    {
        if (cfg.ResolveHost(null).IsWindows)
        {
            Console.WriteLine("selftest-cr: on Windows '\\r' is not collapsed at write time " +
                              "(it is replaced at read time) — the Unix backend check does not apply");
            return 0;
        }

        using var probe = new SshExecutor(cfg);
        var store = new JobStore(probe);
        Console.WriteLine($"logCollapseCr={cfg.LogCollapseCr} logMaxBytes={cfg.LogMaxBytes}");

        // 5000 перерисовок одной строки: сырой поток — сотни КБ, схлопнутый — одна строка.
        var spin = "for i in $(seq 1 5000); do printf 'progress %05d of 5000 %s\\r' $i \"$(head -c 100 /dev/zero | tr '\\0' 'x')\"; done; printf '\\n'; echo DONE";
        var job = store.Start(null, spin, name: "cr-collapse");
        Console.WriteLine($"[start] {job.Id}");

        for (var i = 0; i < 6; i++)
        {
            Thread.Sleep(1500);
            var d = store.Status(null, job.Id, 3);
            Console.WriteLine($"[{i}] state={d.Info.State.ToString().ToLowerInvariant()} log={d.Info.LogBytes} | {d.Tail.Replace("\r", "<CR>").Replace("\n", "<LF>")}");
        }

        var dir = $"{cfg.RemoteStateDir}/{job.Id}";
        Console.WriteLine("[full log, cat -A] " + probe.Run(null, $"cat -A {dir}/log").StdOut.TrimEnd());
        Console.WriteLine("[count of 'progress'] " + probe.Run(null, $"grep -ac progress {dir}/log").StdOut.TrimEnd());

        // И проверим, что при схлопывании работает предел размера (60k разных строк ≈ 12 МБ).
        var loud = "yes \"$(head -c 200 /dev/zero | tr '\\0' 'x')\" | head -n 60000; echo END";
        var big = store.Start(null, loud, name: "cr-cap");
        for (var i = 0; i < 10; i++)
        {
            Thread.Sleep(2000);
            var d = store.Status(null, big.Id, 1);
            Console.WriteLine($"[cap {i}] state={d.Info.State.ToString().ToLowerInvariant()} log={d.Info.LogBytes}");
            if (d.Info.State != JobState.Running)
            {
                break;
            }
        }

        var bdir = $"{cfg.RemoteStateDir}/{big.Id}";
        Console.WriteLine("[cap marker] " + probe.Run(null, $"grep -m1 -a \"log truncated\" {bdir}/log || echo '(none)'").StdOut.TrimEnd());
        Console.WriteLine("[cap tail]  " + probe.Run(null, $"tail -c 40 {bdir}/log").StdOut.TrimEnd());
        Console.WriteLine("[cap filter errors] " + probe.Run(null, $"cat {bdir}/logfilter.err 2>/dev/null | head -3 || echo '(none)'").StdOut.TrimEnd());

        return 0;
    }
}
