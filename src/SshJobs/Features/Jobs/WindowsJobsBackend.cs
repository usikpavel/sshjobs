using System.Globalization;
using System.Text;
using System.Text.Json;
using SshJobs.Features.Ssh;

namespace SshJobs.Features.Jobs;

/// <summary>
/// Windows-backend реестра команд: PowerShell, WMI Win32_Process.Create для detached-запуска,
/// файлы в C:\ProgramData\sshjobs. Процесс переживает закрытие ssh-сессии: sshd убивает дерево
/// своих детей, а WMI создаёт процесс вне его (проверено на реальном Windows-хосте).
/// </summary>
internal sealed class WindowsJobsBackend(SshExecutor ssh) : IJobsBackend
{
    internal const string Platform = "windows";

    /// <summary>
    /// Живость команды: PID из pid-файла существует и его командная строка содержит каталог задачи.
    /// Второе условие отсекает переиспользованный PID. Get-CimInstance читает командную строку
    /// и для процессов, запущенных от другого пользователя (пользователь с правами администратора).
    /// </summary>
    internal const string AliveFunction = """
        function Test-JobAlive([int]$ProcessId, [string]$Dir) {
            $proc = Get-CimInstance Win32_Process -Filter "ProcessId=$ProcessId" -ErrorAction SilentlyContinue
            if ($null -eq $proc) { return $false }
            return ($null -ne $proc.CommandLine -and $proc.CommandLine.IndexOf($Dir, [StringComparison]::OrdinalIgnoreCase) -ge 0)
        }
        """;

    private string StateDir(string? host)
        => ssh.Config.ResolveStateDir(ssh.Config.ResolveHost(host)).TrimEnd('\\');

    private string Dir(string? host, string id)
    {
        JobPaths.EnsureSafeId(id);
        return $"{StateDir(host)}\\{id}";
    }

    public string? Meta(string? host, string id)
    {
        var script = string.Join('\n',
        [
            "[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)",
            $"$f = Join-Path {Ps(Dir(host, id))} 'meta.json'",
            "if (-not (Test-Path -LiteralPath $f)) { '__NO_META__'; exit 0 }",
            "[IO.File]::ReadAllText($f, [Text.Encoding]::UTF8)",
        ]);

        var text = ssh.Run(host, script, 30_000, retryOnConnectionLoss: true, reuseConnection: true).StdOut.Trim();
        return text.Length == 0 || text == "__NO_META__" ? null : text;
    }

    public JobInfo Start(string? host, string command, bool sudo, string? name)
    {
        if (sudo)
        {
            throw new InvalidOperationException(
                "sudo is not supported on Windows: use an account with the required rights");
        }

        var h = ssh.Config.ResolveHost(host);
        var id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        var dir = Dir(host, id);
        var meta = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["host"] = h.Host,
            ["name"] = name,
            ["command"] = command,
            ["sudo"] = false,
            ["platform"] = Platform,
            ["startedUtc"] = DateTime.UtcNow.ToString("O"),
        }, JobMeta.Json);

        var runScript = BuildRunScript(ssh.Config.LogMaxBytes);
        var script = BuildStartScript(dir, command, meta, runScript);

        var result = ssh.Run(host, script, ssh.Config.StartTimeoutMs);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Could not start the job: {result}");
        }

        var pidText = result.StdOut.Trim().Split('\n')[^1].Trim();
        var pid = int.TryParse(pidText, out var p) ? p : 0;
        return new JobInfo(id, pid > 0 ? JobState.Running : JobState.Dead, null, pid > 0 ? pid : null, 0, name);
    }

    /// <summary>
    /// Скрипт запуска: пишет cmd.ps1/run.ps1/launch.ps1/meta.json и создаёт launcher через WMI.
    /// launcher запускает run.ps1 через Start-Process и сразу выходит: иначе WMI-процесс наследует
    /// канал sshd и держит его, пока живёт команда, — ssh_start ждал бы её завершения.
    /// cmd.ps1/run.ps1 — UTF-8 с BOM: PowerShell 5.1 иначе читает их как ANSI и ломает кириллицу.
    /// </summary>
    internal static string BuildStartScript(string dir, string command, string meta, string runScript)
    {
        var cmdPath = dir + "\\cmd.ps1";
        var runPath = dir + "\\run.ps1";
        var launcherPath = dir + "\\launch.ps1";
        var metaPath = dir + "\\meta.json";
        var launch = BuildLaunchCommandLine(launcherPath, dir);

        return string.Join('\n',
        [
            "$ErrorActionPreference = 'Stop'",
            "$ProgressPreference = 'SilentlyContinue'",
            "[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)",
            $"$dir = {Ps(dir)}",
            $"$cmdText = {PsFromText(command)}",
            // Синтаксическая ошибка команды видна до создания каталога и запуска через WMI:
            // job не создаётся, а ssh_start/ssh_exec возвращают ошибку сразу (задача 81).
            "$parseTokens = $null",
            "$parseErrors = $null",
            "[System.Management.Automation.Language.Parser]::ParseInput($cmdText, [ref]$parseTokens, [ref]$parseErrors) | Out-Null",
            "if ($null -ne $parseErrors -and $parseErrors.Count -gt 0) {",
            "    foreach ($parseError in $parseErrors) {",
            "        [Console]::Error.WriteLine(('PowerShell syntax error at line {0}, column {1}: {2}' -f $parseError.Extent.StartLineNumber, $parseError.Extent.StartColumnNumber, $parseError.Message))",
            "    }",
            "    exit 2",
            "}",
            "[IO.Directory]::CreateDirectory($dir) | Out-Null",
            "$utf8Bom = [Text.UTF8Encoding]::new($true)",
            "$utf8 = [Text.UTF8Encoding]::new($false)",
            // cmd.ps1 читает PowerShell 5.1 из файла: без BOM он считает файл ANSI и ломает кириллицу.
            $"[IO.File]::WriteAllText({Ps(cmdPath)}, $cmdText, $utf8Bom)",
            $"[IO.File]::WriteAllText({Ps(runPath)}, {PsFromText(runScript)}, $utf8Bom)",
            $"[IO.File]::WriteAllText({Ps(launcherPath)}, {PsFromText(BuildLauncherScript())}, $utf8Bom)",
            $"[IO.File]::WriteAllText({Ps(metaPath)}, {PsFromText(meta)}, $utf8)",
            // WMI создаёт процесс вне дерева sshd — иначе OpenSSH убивает его при закрытии сессии.
            $"$res = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{{ CommandLine = {Ps(launch)}; CurrentDirectory = $dir }}",
            "if ($res.ReturnValue -ne 0) { throw \"Win32_Process.Create: rc=$($res.ReturnValue)\" }",
            // PID пишет launcher (это PID run.ps1); ждём файл, а не завершения команды.
            "$pidFile = Join-Path $dir 'pid'",
            "$deadline = [DateTime]::UtcNow.AddSeconds(10)",
            "while (-not (Test-Path -LiteralPath $pidFile) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 200 }",
            "if (-not (Test-Path -LiteralPath $pidFile)) { throw 'launcher did not write the pid' }",
            "[IO.File]::ReadAllText($pidFile, [Text.Encoding]::ASCII)",
        ]);
    }

    /// <summary>
    /// Launcher: запускает run.ps1 отдельным процессом (Start-Process не наследует каналы sshd)
    /// и пишет его PID. Сам launcher выходит сразу — канал sshd закрывается, ssh_start не ждёт команду.
    /// </summary>
    internal static string BuildLauncherScript() => """
        param([string]$JobDir)
        $ErrorActionPreference = 'Stop'
        $run = Join-Path $JobDir 'run.ps1'
        $arg = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$run`" `"$JobDir`""
        $p = Start-Process powershell.exe -ArgumentList $arg -WindowStyle Hidden -PassThru
        [IO.File]::WriteAllText((Join-Path $JobDir 'pid'), [string]$p.Id, [Text.Encoding]::ASCII)
        """;

    public JobDigest Status(string? host, string id, int digestLines, int? maxBytes)
    {
        var r = ssh.Run(host, BuildStatusScript(Dir(host, id), digestLines), 60_000, null, maxBytes, retryOnConnectionLoss: true, reuseConnection: true);
        var (head, tail) = JobText.Split(r.StdOut, "---tail---");
        var fields = JobText.ParseKeyValues(head);

        var state = fields.GetValueOrDefault("state") switch
        {
            "running" => JobState.Running,
            "done" => JobState.Done,
            "dead" => JobState.Dead,
            _ => JobState.Missing,
        };

        var info = new JobInfo(
            id,
            state,
            int.TryParse(fields.GetValueOrDefault("rc"), out var rc) ? rc : null,
            int.TryParse(fields.GetValueOrDefault("pid"), out var pid) ? pid : null,
            long.TryParse(fields.GetValueOrDefault("logBytes"), out var size) ? size : 0,
            string.IsNullOrEmpty(fields.GetValueOrDefault("name")) ? null : fields["name"]);

        return new JobDigest(info, NormalizeNewlines(tail).TrimEnd('\n'), r.Truncated);
    }

    /// <summary>Скрипт статуса: state/pid/rc/logBytes/name и хвост лога.</summary>
    internal static string BuildStatusScript(string dir, int digestLines) => """
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        $ProgressPreference = 'SilentlyContinue'
        $ErrorActionPreference = 'Stop'
        $d = __DIR__
        if (-not (Test-Path -LiteralPath $d -PathType Container)) { 'state=missing'; exit 0 }
        __ALIVE__
        $jobPid = ''
        $pidFile = Join-Path $d 'pid'
        if (Test-Path -LiteralPath $pidFile) { $jobPid = ([IO.File]::ReadAllText($pidFile, [Text.Encoding]::ASCII)).Trim() }
        $rc = ''
        $rcFile = Join-Path $d 'rc'
        if (Test-Path -LiteralPath $rcFile) { $rc = ([IO.File]::ReadAllText($rcFile, [Text.Encoding]::ASCII)).Trim() }
        if ($rc -ne '') { $st = 'done' }
        elseif ($jobPid -ne '' -and (Test-JobAlive ([int]$jobPid) $d)) { $st = 'running' }
        else { $st = 'dead' }
        'state=' + $st
        'pid=' + $jobPid
        'rc=' + $rc
        $logFile = Join-Path $d 'log'
        $size = 0
        if (Test-Path -LiteralPath $logFile) { $size = (Get-Item -LiteralPath $logFile).Length }
        'logBytes=' + $size
        $metaFile = Join-Path $d 'meta.json'
        if (Test-Path -LiteralPath $metaFile) {
            $meta = [IO.File]::ReadAllText($metaFile, [Text.Encoding]::UTF8) | ConvertFrom-Json
            if ($null -ne $meta.name) { 'name=' + [string]$meta.name }
        }
        '---tail---'
        if (Test-Path -LiteralPath $logFile) {
            $text = [IO.File]::ReadAllText($logFile, [Text.Encoding]::UTF8)
            $text = $text.Replace("`r`n", "`n").Replace("`r", "`n")
            ($text -split "`n" | Select-Object -Last __DIGEST__) -join "`n"
        }
        """.Replace("__DIR__", Ps(dir)).Replace("__ALIVE__", AliveFunction)
             .Replace("__DIGEST__", Math.Max(0, digestLines).ToString(CultureInfo.InvariantCulture));

    public LogWindow Tail(string? host, string id, long offset, int? maxBytes)
    {
        var cap = Math.Max(0, maxBytes ?? ssh.Config.MaxOutputBytes);
        var script = BuildTailScript(Dir(host, id), Math.Max(0, offset), cap);
        var r = ssh.Run(host, script, 60_000, null, cap * 2 + 4096, retryOnConnectionLoss: true, reuseConnection: true);
        var (head, body) = JobText.Split(r.StdOut, "---data---");
        var fields = JobText.ParseKeyValues(head);
        var bytes = DecodeBase64(body);
        var total = long.TryParse(fields.GetValueOrDefault("total"), out var t) ? t : 0;
        var from = long.TryParse(fields.GetValueOrDefault("from"), out var f) ? f : 0;
        var to = long.TryParse(fields.GetValueOrDefault("to"), out var x) ? x : from;
        var reset = fields.GetValueOrDefault("reset") == "1";
        return new LogWindow(Encoding.UTF8.GetString(bytes), from, to, total, to < total, reset);
    }

    /// <summary>
    /// Окно лога по байтовому смещению. Данные отдаём в base64: PowerShell stdout — текст, а курсор
    /// должен считаться в байтах, а не в символах (как tail -c на Linux).
    /// </summary>
    internal static string BuildTailScript(string dir, long offset, int cap) => """
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        $ErrorActionPreference = 'Stop'
        $d = __DIR__
        $f = Join-Path $d 'log'
        if (-not (Test-Path -LiteralPath $f)) { 'total=0'; 'from=0'; 'to=0'; 'reset=0'; '---data---'; exit 0 }
        $fs = [IO.File]::Open($f, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        try {
            $size = $fs.Length
            $from = [int64]__OFFSET__
            $reset = 0
            if ($from -gt $size) { $from = 0; $reset = 1 }
            $n = [int][Math]::Min($size - $from, [int64]__CAP__)
            $fs.Position = $from
            $buf = New-Object byte[] $n
            $read = 0
            while ($read -lt $n) {
                $r = $fs.Read($buf, $read, $n - $read)
                if ($r -le 0) { break }
                $read += $r
            }
        } finally { $fs.Dispose() }
        'total=' + $size
        'from=' + $from
        'to=' + ($from + $read)
        'reset=' + $reset
        '---data---'
        [Convert]::ToBase64String($buf, 0, $read)
        """.Replace("__DIR__", Ps(dir))
             .Replace("__OFFSET__", offset.ToString(CultureInfo.InvariantCulture))
             .Replace("__CAP__", cap.ToString(CultureInfo.InvariantCulture));

    public LogWindow Head(string? host, string id, int lines, int? maxBytes)
    {
        var cap = Math.Max(1, maxBytes ?? ssh.Config.MaxOutputBytes);
        var script = BuildHeadScript(Dir(host, id), Math.Max(1, lines), cap);
        var r = ssh.Run(host, script, 60_000, null, cap * 2 + 4096, retryOnConnectionLoss: true, reuseConnection: true);
        var (head, body) = JobText.Split(r.StdOut, "---data---");
        var fields = JobText.ParseKeyValues(head);
        var bytes = DecodeBase64(body);
        var total = long.TryParse(fields.GetValueOrDefault("total"), out var t) ? t : 0;
        return new LogWindow(Encoding.UTF8.GetString(bytes), 0, bytes.Length, total, total > bytes.Length);
    }

    /// <summary>Первые строки лога (CR → LF, как в Linux-head).</summary>
    internal static string BuildHeadScript(string dir, int lines, int cap) => """
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        $ErrorActionPreference = 'Stop'
        $d = __DIR__
        $f = Join-Path $d 'log'
        $total = 0
        if (Test-Path -LiteralPath $f) { $total = (Get-Item -LiteralPath $f).Length }
        'total=' + $total
        '---data---'
        if (Test-Path -LiteralPath $f) {
            $text = [IO.File]::ReadAllText($f, [Text.Encoding]::UTF8)
            $text = $text.Replace("`r`n", "`n").Replace("`r", "`n")
            $head = ($text -split "`n" | Select-Object -First __LINES__) -join "`n"
            $bytes = [Text.Encoding]::UTF8.GetBytes($head)
            if ($bytes.Length -gt __CAP__) { $bytes = [byte[]]$bytes[0..(__CAP__ - 1)] }
            [Convert]::ToBase64String($bytes)
        }
        """.Replace("__DIR__", Ps(dir))
             .Replace("__LINES__", lines.ToString(CultureInfo.InvariantCulture))
             .Replace("__CAP__", cap.ToString(CultureInfo.InvariantCulture));

    public string Grep(string? host, string id, string pattern, int maxMatches, int context, bool ignoreCase)
    {
        var script = BuildGrepScript(Dir(host, id), pattern, Math.Max(1, maxMatches), Math.Max(0, context), ignoreCase);
        return NormalizeNewlines(ssh.Run(host, script, 60_000, retryOnConnectionLoss: true, reuseConnection: true).StdOut).TrimEnd('\n');
    }

    /// <summary>Поиск по логу НА МАШИНЕ (Select-String-подобный цикл), чтобы не тянуть весь лог.</summary>
    internal static string BuildGrepScript(string dir, string pattern, int maxMatches, int context, bool ignoreCase) => """
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        $ErrorActionPreference = 'Stop'
        $d = __DIR__
        $f = Join-Path $d 'log'
        if (-not (Test-Path -LiteralPath $f)) { 'no log'; exit 0 }
        $pattern = __PATTERN__
        $options = [Text.RegularExpressions.RegexOptions]::None
        if (__IGNORE__) { $options = $options -bor [Text.RegularExpressions.RegexOptions]::IgnoreCase }
        try { $rx = New-Object Text.RegularExpressions.Regex($pattern, $options) }
        catch { 'regex error: ' + $_.Exception.Message; exit 0 }
        $text = [IO.File]::ReadAllText($f, [Text.Encoding]::UTF8)
        $text = $text.Replace("`r`n", "`n").Replace("`r", "`n")
        $lines = $text -split "`n"
        $found = 0
        $out = New-Object System.Collections.Generic.List[string]
        for ($i = 0; $i -lt $lines.Length; $i++) {
            if (-not $rx.IsMatch($lines[$i])) { continue }
            $from = [Math]::Max(0, $i - __CONTEXT__)
            $to = [Math]::Min($lines.Length - 1, $i + __CONTEXT__)
            for ($j = $from; $j -le $to; $j++) { $out.Add(('{0}:{1}' -f ($j + 1), $lines[$j])) }
            $found++
            if ($found -ge __MAX__) { break }
        }
        if ($found -eq 0) { '(no matches)' } else { $out -join "`n" }
        """.Replace("__DIR__", Ps(dir))
             .Replace("__PATTERN__", PsFromText(pattern))
             .Replace("__IGNORE__", ignoreCase ? "$true" : "$false")
             .Replace("__CONTEXT__", context.ToString(CultureInfo.InvariantCulture))
             .Replace("__MAX__", maxMatches.ToString(CultureInfo.InvariantCulture));

    public string Kill(string? host, string id, bool sudo)
    {
        // sudo на Windows нет: пользователь и так администратор, taskkill /T работает без элевации.
        return ssh.Run(host, BuildKillScript(Dir(host, id)), 30_000).StdOut.Trim();
    }

    internal static string BuildKillScript(string dir) => """
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        $ErrorActionPreference = 'Continue'
        $d = __DIR__
        __ALIVE__
        if (-not (Test-Path -LiteralPath $d -PathType Container)) { 'missing'; exit 0 }
        $rcFile = Join-Path $d 'rc'
        if (Test-Path -LiteralPath $rcFile) { 'already-done'; exit 0 }
        $pidFile = Join-Path $d 'pid'
        $jobPid = ''
        if (Test-Path -LiteralPath $pidFile) { $jobPid = ([IO.File]::ReadAllText($pidFile, [Text.Encoding]::ASCII)).Trim() }
        if ($jobPid -eq '' -or -not (Test-JobAlive ([int]$jobPid) $d)) { 'not-alive'; exit 0 }
        & taskkill.exe /PID $jobPid /T /F *> $null
        Start-Sleep -Milliseconds 700
        if (-not (Test-JobAlive ([int]$jobPid) $d)) {
            if (-not (Test-Path -LiteralPath $rcFile)) { [IO.File]::WriteAllText($rcFile, '137', [Text.Encoding]::ASCII) }
            'killed'
        } else {
            'still-alive'
        }
        """.Replace("__DIR__", Ps(dir)).Replace("__ALIVE__", AliveFunction);

    public IReadOnlyList<JobInfo> List(string? host)
    {
        var r = ssh.Run(host, BuildListScript(StateDir(host)), 60_000, retryOnConnectionLoss: true, reuseConnection: true);
        if (r.ExitCode != 0)
        {
            throw new InvalidOperationException($"ssh_jobs: the command exited with code {r.ExitCode}: {r.StdErr}");
        }

        var list = new List<JobInfo>();
        foreach (var line in NormalizeNewlines(r.StdOut).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('|');
            if (parts.Length < 8)
            {
                continue;
            }

            list.Add(new JobInfo(
                parts[0],
                parts[1] switch
                {
                    "running" => JobState.Running,
                    "done" => JobState.Done,
                    _ => JobState.Dead,
                },
                int.TryParse(parts[2], out var rc) ? rc : null,
                int.TryParse(parts[3], out var pid) ? pid : null,
                long.TryParse(parts[4], out var size) ? size : 0,
                string.IsNullOrEmpty(parts[5]) ? null : parts[5],
                string.IsNullOrEmpty(parts[6]) ? null : parts[6],
                long.TryParse(parts[7], out var ended) ? ended : null));
        }

        return list.OrderBy(j => j.Id).ToList();
    }

    internal static string BuildListScript(string stateDir) => """
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        $ProgressPreference = 'SilentlyContinue'
        $ErrorActionPreference = 'Continue'
        $state = __STATE__
        if (-not (Test-Path -LiteralPath $state -PathType Container)) { exit 0 }
        __ALIVE__
        $epoch = [datetime]::SpecifyKind([datetime]'1970-01-01', [DateTimeKind]::Utc)
        foreach ($item in Get-ChildItem -LiteralPath $state -Directory -ErrorAction SilentlyContinue) {
            $id = $item.Name
            if ($id -notmatch '^\d{8}-\d{6}-[0-9a-f]{6}$') { continue }
            $d = $item.FullName
            $jobPid = ''
            $pidFile = Join-Path $d 'pid'
            if (Test-Path -LiteralPath $pidFile) { $jobPid = ([IO.File]::ReadAllText($pidFile, [Text.Encoding]::ASCII)).Trim() }
            $rc = ''
            $rcFile = Join-Path $d 'rc'
            if (Test-Path -LiteralPath $rcFile) { $rc = ([IO.File]::ReadAllText($rcFile, [Text.Encoding]::ASCII)).Trim() }
            if ($rc -ne '') { $st = 'done' }
            elseif ($jobPid -ne '' -and (Test-JobAlive ([int]$jobPid) $d)) { $st = 'running' }
            else { $st = 'dead' }
            $logFile = Join-Path $d 'log'
            $size = 0
            if (Test-Path -LiteralPath $logFile) { $size = (Get-Item -LiteralPath $logFile).Length }
            $name = ''
            $started = ''
            $metaFile = Join-Path $d 'meta.json'
            if (Test-Path -LiteralPath $metaFile) {
                try {
                    $meta = [IO.File]::ReadAllText($metaFile, [Text.Encoding]::UTF8) | ConvertFrom-Json
                    if ($null -ne $meta.name) { $name = [string]$meta.name }
                    if ($null -ne $meta.startedUtc) { $started = [string]$meta.startedUtc }
                } catch { }
            }
            $ended = ''
            if (Test-Path -LiteralPath $rcFile) {
                $ended = [int64](((Get-Item -LiteralPath $rcFile).LastWriteTimeUtc - $epoch).TotalSeconds)
            }
            "$id|$st|$rc|$jobPid|$size|$name|$started|$ended"
        }
        """.Replace("__STATE__", Ps(stateDir)).Replace("__ALIVE__", AliveFunction);

    public CleanupResult Cleanup(string? host, int olderThanHours)
    {
        var limitMinutes = Math.Max(0, olderThanHours) * 60;
        var r = ssh.Run(host, BuildCleanupScript(StateDir(host), limitMinutes), 180_000);
        if (r.ExitCode != 0)
        {
            throw new InvalidOperationException($"ssh_cleanup: the command exited with code {r.ExitCode}: {r.StdErr}");
        }

        return ParseCleanup(r.StdOut);
    }

    internal static string BuildCleanupScript(string stateDir, int limitMinutes) => """
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        $ProgressPreference = 'SilentlyContinue'
        $ErrorActionPreference = 'Continue'
        $state = __STATE__
        $limit = __LIMIT__
        $removed = 0; $kept = 0; $failed = 0
        if (-not (Test-Path -LiteralPath $state -PathType Container)) {
            'removed=0'; 'kept=0'; 'failed=0'; exit 0
        }
        __ALIVE__
        $now = [DateTime]::UtcNow
        foreach ($item in Get-ChildItem -LiteralPath $state -Directory -ErrorAction SilentlyContinue) {
            $id = $item.Name
            if ($id -notmatch '^\d{8}-\d{6}-[0-9a-f]{6}$') { continue }
            $d = $item.FullName
            $jobPid = ''
            $pidFile = Join-Path $d 'pid'
            if (Test-Path -LiteralPath $pidFile) { $jobPid = ([IO.File]::ReadAllText($pidFile, [Text.Encoding]::ASCII)).Trim() }
            $rc = ''
            $rcFile = Join-Path $d 'rc'
            if (Test-Path -LiteralPath $rcFile) { $rc = ([IO.File]::ReadAllText($rcFile, [Text.Encoding]::ASCII)).Trim() }
            if ($rc -eq '' -and $jobPid -ne '' -and (Test-JobAlive ([int]$jobPid) $d)) { $kept++; continue }
            $ts = $item.LastWriteTimeUtc
            if (Test-Path -LiteralPath $rcFile) { $ts = (Get-Item -LiteralPath $rcFile).LastWriteTimeUtc }
            if (($now - $ts).TotalMinutes -ge $limit) {
                try { Remove-Item -LiteralPath $d -Recurse -Force -ErrorAction Stop; $removed++ } catch { $failed++ }
            } else { $kept++ }
        }
        'removed=' + $removed
        'kept=' + $kept
        'failed=' + $failed
        """.Replace("__STATE__", Ps(stateDir))
             .Replace("__LIMIT__", limitMinutes.ToString(CultureInfo.InvariantCulture))
             .Replace("__ALIVE__", AliveFunction);

    public CleanupResult Remove(string? host, IReadOnlyList<string> ids)
    {
        var safe = ids.Where(JobPaths.IsSafeId).ToList();
        if (safe.Count == 0)
        {
            return new CleanupResult(0, 0);
        }

        var r = ssh.Run(host, BuildRemoveScript(StateDir(host), safe), 60_000);
        if (r.ExitCode != 0)
        {
            throw new InvalidOperationException($"ssh_delete: the command exited with code {r.ExitCode}: {r.StdErr}");
        }

        return ParseCleanup(r.StdOut);
    }

    internal static string BuildRemoveScript(string stateDir, IReadOnlyList<string> ids) => """
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        $ProgressPreference = 'SilentlyContinue'
        $ErrorActionPreference = 'Continue'
        $state = __STATE__
        $removed = 0; $kept = 0; $failed = 0
        __ALIVE__
        foreach ($id in @(__IDS__)) {
            $d = Join-Path $state $id
            if (-not (Test-Path -LiteralPath $d -PathType Container)) { continue }
            $jobPid = ''
            $pidFile = Join-Path $d 'pid'
            if (Test-Path -LiteralPath $pidFile) { $jobPid = ([IO.File]::ReadAllText($pidFile, [Text.Encoding]::ASCII)).Trim() }
            $rc = ''
            $rcFile = Join-Path $d 'rc'
            if (Test-Path -LiteralPath $rcFile) { $rc = ([IO.File]::ReadAllText($rcFile, [Text.Encoding]::ASCII)).Trim() }
            if ($rc -eq '' -and $jobPid -ne '' -and (Test-JobAlive ([int]$jobPid) $d)) { $kept++; continue }
            try { Remove-Item -LiteralPath $d -Recurse -Force -ErrorAction Stop; $removed++ } catch { $failed++ }
        }
        'removed=' + $removed
        'kept=' + $kept
        'failed=' + $failed
        """.Replace("__STATE__", Ps(stateDir))
             .Replace("__IDS__", string.Join(", ", ids.Select(Ps)))
             .Replace("__ALIVE__", AliveFunction);

    /// <summary>Командная строка запуска run.ps1 через WMI: -File виден в Win32_Process.CommandLine.</summary>
    internal static string BuildLaunchCommandLine(string runScriptPath, string dir)
        => "powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File " +
           WinArg(runScriptPath) + " " + WinArg(dir);

    /// <summary>
    /// run.ps1 команды: запускает cmd.ps1, пишет UTF-8-лог (без BOM) и rc. Предел лога держится
    /// по ходу выполнения (Trim-Log раз в 2 с): при превышении остаются начало 1/4 и конец 1/2.
    /// logCollapseCr на Windows не меняет файл — CR заменяется при чтении (Status/Head/Tail).
    /// </summary>
    internal static string BuildRunScript(long maxBytes) => """
        param([string]$JobDir)
        # Сторонние программы при перенаправленном stdout пишут в ANSI-кодировке (CP1251 на
        # русской Windows), а новый процесс run.ps1 по умолчанию декодирует их OEM-кодировкой
        # консоли (CP866). Без этой строки кириллица превращается в мохибейк.
        [Console]::OutputEncoding = [Text.Encoding]::Default
        $ErrorActionPreference = 'Continue'
        $ProgressPreference = 'SilentlyContinue'
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        $logPath = Join-Path $JobDir 'log'
        $sw = New-Object System.IO.StreamWriter($logPath, $true, $utf8)
        $sw.AutoFlush = $true
        $MaxBytes = __MAX_BYTES__
        $lastCap = [DateTime]::UtcNow
        $global:LASTEXITCODE = $null
        $failed = $false

        function Trim-Log {
            if ($MaxBytes -le 0) { return }
            $sw.Flush()
            $size = (Get-Item -LiteralPath $logPath).Length
            if ($size -le $MaxBytes) { return }
            $sw.Dispose()
            $headBytes = [long]($MaxBytes / 4)
            $tailBytes = [long]($MaxBytes / 2)
            $fs = [IO.File]::Open($logPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
            try {
                $head = New-Object byte[] $headBytes
                $headRead = $fs.Read($head, 0, $head.Length)
                $fs.Position = [Math]::Max(0, $size - $tailBytes)
                $tail = New-Object byte[] $tailBytes
                $tailRead = $fs.Read($tail, 0, $tail.Length)
            } finally { $fs.Dispose() }
            while ($headRead -gt 0 -and $head[$headRead - 1] -ge 0x80 -and $head[$headRead - 1] -lt 0xC0) { $headRead-- }
            $skip = 0
            while ($skip -lt $tailRead -and $tail[$skip] -ge 0x80 -and $tail[$skip] -lt 0xC0) { $skip++ }
            $skipped = $size - $headRead - ($tailRead - $skip)
            $marker = [Text.Encoding]::UTF8.GetBytes("`n[sshjobs] log truncated: skipped $skipped bytes in the middle`n`n")
            $out = [IO.File]::Open($logPath, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::ReadWrite)
            try {
                $out.Write($head, 0, $headRead)
                $out.Write($marker, 0, $marker.Length)
                $out.Write($tail, $skip, $tailRead - $skip)
            } finally { $out.Dispose() }
            $script:sw = New-Object System.IO.StreamWriter($logPath, $true, $utf8)
            $script:sw.AutoFlush = $true
        }

        try {
            & (Join-Path $JobDir 'cmd.ps1') *>&1 | ForEach-Object {
                $sw.WriteLine($_)
                if ($MaxBytes -gt 0 -and (([DateTime]::UtcNow - $lastCap).TotalSeconds -ge 2)) {
                    $lastCap = [DateTime]::UtcNow
                    try { Trim-Log } catch { }
                }
            }
        } catch {
            $failed = $true
            $sw.WriteLine($_)
        }
        if ($MaxBytes -gt 0) { try { Trim-Log } catch { } }
        $code = if ($null -ne $LASTEXITCODE) { $LASTEXITCODE } elseif ($failed) { 1 } else { 0 }
        $sw.Dispose()
        Set-Content -Path (Join-Path $JobDir 'rc') -Value $code -Encoding ascii
        """.Replace("__MAX_BYTES__", maxBytes.ToString(CultureInfo.InvariantCulture));

    private static CleanupResult ParseCleanup(string text)
    {
        var fields = JobText.ParseKeyValues(text);
        return new CleanupResult(
            int.TryParse(fields.GetValueOrDefault("removed"), out var a) ? a : 0,
            int.TryParse(fields.GetValueOrDefault("kept"), out var b) ? b : 0,
            int.TryParse(fields.GetValueOrDefault("failed"), out var c) ? c : 0);
    }

    /// <summary>PowerShell отдаёт строки с CRLF — дальше разбираем как LF.</summary>
    internal static string NormalizeNewlines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static byte[] DecodeBase64(string body)
    {
        var b64 = body.Trim();
        return b64.Length == 0 ? [] : Convert.FromBase64String(b64);
    }

    /// <summary>PowerShell-литерал строки в одинарных кавычках (кавычка удваивается).</summary>
    internal static string Ps(string value) => "'" + value.Replace("'", "''") + "'";

    /// <summary>Выражение PowerShell, возвращающее строку из base64 UTF-8 — без экранирования и кодировок.</summary>
    private static string PsFromText(string text)
        => "[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(" +
           Ps(Convert.ToBase64String(Encoding.UTF8.GetBytes(text))) + "))";

    private static string WinArg(string value) => "\"" + value + "\"";
}
