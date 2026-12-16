using System.Text;
using System.Text.Json;
using SshJobs.Features.Ssh;

namespace SshJobs.Features.Jobs;

/// <summary>
/// Linux-backend реестра команд: /var/tmp/sshjobs/&lt;id&gt;/{cmd.sh,run.sh,meta.json,pid,log,rc}.
/// Источник истины — файлы на машине (см. задачу 012): они переживают и разрыв ssh, и перезапуск сервиса.
/// </summary>
internal sealed class LinuxJobsBackend(SshExecutor ssh) : IJobsBackend
{
    /// <summary>
    /// Фильтр лога «как в терминале»: в файл попадает только то, что «осталось видимым».
    /// '\r' возвращает каретку, но строку НЕ стирает — новый сегмент перезаписывает её начало,
    /// а хвост прежнего текста остаётся (ровно как на экране терминала). Незавершённая строка
    /// перерисовывается на месте (раз в 2 с), поэтому прогресс виден живьём, а промежуточные
    /// значения в файле не копятся. Он же держит предел размера: начало + конец.
    /// </summary>
    private const string LogFilterPy = """
        #!/usr/bin/env python3
        import os, select, sys, time

        log_path = sys.argv[1]
        max_bytes = int(sys.argv[2])
        head_bytes = int(sys.argv[3])
        tail_bytes = int(sys.argv[4])
        flush_interval = 2.0

        out = open(log_path, "ab", buffering=0)
        start = 0            # размер зафиксированной части файла
        line = bytearray()   # видимая часть текущей строки
        seg = bytearray()    # текущий сегмент (текст после последнего \r)
        last_flush = time.time()

        def visible_now():
            if len(seg) >= len(line):
                return bytes(seg)
            return bytes(seg) + bytes(line[len(seg):])

        def show():
            out.truncate(start)
            out.write(visible_now())

        def overlay_seg():
            # накладываем завершённый сегмент на строку
            global seg
            if len(seg) >= len(line):
                line[:] = seg
            else:
                line[:len(seg)] = seg
            seg = bytearray()

        def commit_line():
            global start, line
            overlay_seg()
            out.truncate(start)
            out.write(bytes(line) + b"\n")
            start += len(line) + 1
            line = bytearray()

        def enforce_cap():
            global start, line, seg
            size = os.path.getsize(log_path)
            if max_bytes <= 0 or size <= max_bytes:
                return
            with open(log_path, "rb") as f:
                head = f.read(head_bytes)
                f.seek(max(0, size - tail_bytes))
                tail = f.read()
            skipped = size - head_bytes - tail_bytes
            marker = ("\n[sshjobs] log truncated: skipped %d bytes in the middle\n\n" % skipped).encode()
            with open(log_path, "wb") as f:
                f.write(head + marker + tail)
            start = os.path.getsize(log_path)
            line = bytearray()
            seg = bytearray()

        fd = sys.stdin.fileno()
        while True:
            ready, _, _ = select.select([fd], [], [], 0.5)
            if ready:
                data = os.read(fd, 65536)
                if not data:
                    break
                pos = 0
                while pos < len(data):
                    cr = data.find(b"\r", pos)
                    lf = data.find(b"\n", pos)
                    if cr < 0 and lf < 0:
                        seg.extend(data[pos:])
                        break
                    if cr >= 0 and (lf < 0 or cr < lf):
                        seg.extend(data[pos:cr])
                        overlay_seg()
                        pos = cr + 1
                    else:
                        seg.extend(data[pos:lf])
                        commit_line()
                        pos = lf + 1
                show()
            if time.time() - last_flush >= flush_interval:
                show()
                enforce_cap()
                last_flush = time.time()

        if len(line) or len(seg):
            commit_line()
        enforce_cap()
        out.flush()
        """;

    private const string RunScriptHeader =
        "#!/bin/bash\n" +
        "d=\"$1\"\n" +
        "echo $$ > \"$d/pid\"\n";

    /// <summary>
    /// run.sh команды. Лог пишем в режиме append (`&gt;&gt;`), чтобы его можно было обрезать:
    /// функция trim() оставляет начало и конец, выбрасывая середину. Она вызывается и по таймеру
    /// (пока команда идёт), и один раз после её завершения — короткая команда успевает выдать
    /// больше лимита до первого тика.
    /// </summary>
    private string RunScript(long logMaxBytes, bool collapseCr)
    {
        var sb = new StringBuilder(RunScriptHeader);

        if (collapseCr)
        {
            // Фильтр схлопывает '\r'-перерисовку и сам держит предел размера — bash-обрезчик не нужен.
            sb.Append($"printf '%s' {Q(JobText.B64(LogFilterPy))} | base64 -d > \"$d/logfilter.py\"\n");
            sb.Append("if command -v python3 >/dev/null 2>&1; then\n");
            sb.Append($"  bash \"$d/cmd.sh\" 2>&1 | python3 \"$d/logfilter.py\" \"$d/log\" {logMaxBytes} {logMaxBytes / 4} {logMaxBytes / 2} 2>\"$d/logfilter.err\"\n");
            sb.Append("  rc=${PIPESTATUS[0]}\n");
            sb.Append("else\n");
            sb.Append("  bash \"$d/cmd.sh\" >> \"$d/log\" 2>&1\n");
            sb.Append("  rc=$?\n");
            sb.Append("fi\n");
            sb.Append("echo $rc > \"$d/rc\"\n");
            sb.Append("exit $rc\n");
            return sb.ToString();
        }

        if (logMaxBytes > 0)
        {
            sb.Append(TrimScript(logMaxBytes));
        }

        sb.Append("bash \"$d/cmd.sh\" >> \"$d/log\" 2>&1\n");
        sb.Append("rc=$?\n");
        sb.Append("echo $rc > \"$d/rc\"\n");
        if (logMaxBytes > 0)
        {
            sb.Append("trim\n");
        }

        sb.Append("exit $rc\n");
        return sb.ToString();
    }

    /// <summary>Обрезка сырого лога: начало 1/4 + конец 1/2, середина выбрасывается.</summary>
    private static string TrimScript(long logMaxBytes)
    {
        var head = logMaxBytes / 4;
        var tail = logMaxBytes / 2;
        return string.Join('\n',
        [
            "# Обрезка лога: оставляем начало и конец, середину выбрасываем.",
            "trim() {",
            "  mkdir \"$d/.trim.lock\" 2>/dev/null || return 0",
            "  sz=$(stat -c%s \"$d/log\" 2>/dev/null || echo 0)",
            $"  if [ \"$sz\" -gt {logMaxBytes} ]; then",
            $"    if head -c {head} \"$d/log\" > \"$d/.log.new\" 2>/dev/null; then",
            $"      printf '\\n[sshjobs] log truncated: skipped %s bytes in the middle\\n\\n' \"$((sz - {head} - {tail}))\" >> \"$d/.log.new\"",
            $"      tail -c {tail} \"$d/log\" >> \"$d/.log.new\" 2>/dev/null",
            "      cat \"$d/.log.new\" > \"$d/log\"",
            "      rm -f \"$d/.log.new\"",
            "    fi",
            "  fi",
            "  rmdir \"$d/.trim.lock\"",
            "}",
            string.Empty,
            "(",
            "  while kill -0 $$ 2>/dev/null; do",
            "    sleep 3",
            "    trim",
            "  done",
            ") &",
            string.Empty,
        ]);
    }

    // sudo читает пароль из stdin, поэтому stdin sudo — канал ssh; у самой команды stdin уводим в /dev/null.
    private const string LaunchScript =
        "setsid bash \"$0\" \"$1\" < /dev/null > /dev/null 2>&1 & sleep 0.7; cat \"$1/pid\" 2>/dev/null || echo 0";

    private string StateDir(string? host) => ssh.Config.ResolveStateDir(ssh.Config.ResolveHost(host));

    private string Dir(string? host, string id)
    {
        JobPaths.EnsureSafeId(id);
        return $"{StateDir(host)}/{id}";
    }

    /// <summary>Содержимое meta.json команды (команда, имя, хост, время старта) — как есть, для дашборда.</summary>
    public string? Meta(string? host, string id)
    {
        var script = string.Join('\n',
        [
            $"d={Q(Dir(host, id))}",
            "[ -f \"$d/meta.json\" ] || { echo __NO_META__; exit 0; }",
            "cat \"$d/meta.json\"",
        ]);

        var text = ssh.Run(host, script, 30_000, retryOnConnectionLoss: true).StdOut.Trim();
        return text.Length == 0 || text == "__NO_META__" ? null : text;
    }

    public JobInfo Start(string? host, string command, bool sudo, string? name)
    {
        var id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        var dir = Dir(host, id);
        var meta = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["host"] = ssh.Config.ResolveHost(host).Host,
            ["name"] = name,
            ["command"] = command,
            ["sudo"] = sudo,
            ["platform"] = "linux",
            ["startedUtc"] = DateTime.UtcNow.ToString("O"),
        }, JobMeta.Json);

        var launch = (sudo ? "sudo -S -p '' " : string.Empty) +
                     $"bash -c {Q(LaunchScript)} {Q($"{dir}/run.sh")} {Q(dir)}";
        var script = string.Join('\n',
        [
            "set -e",
            $"d={Q(dir)}",
            "mkdir -p \"$d\"",
            // 2770, а не 750: каталог общий для всех пользователей из hosts.json — иначе очистка
            // под pafnuty не может удалить команды, созданные winborg (нет права писать в каталог).
            "chmod 2770 \"$d\"",
            $"printf '%s' {Q(JobText.B64(command))} | base64 -d > \"$d/cmd.sh\"",
            $"printf '%s' {Q(JobText.B64(RunScript(ssh.Config.LogMaxBytes, ssh.Config.LogCollapseCr)))} | base64 -d > \"$d/run.sh\"",
            $"printf '%s' {Q(JobText.B64(meta))} | base64 -d > \"$d/meta.json\"",
            launch,
        ]);

        var result = ssh.Run(host, script, ssh.Config.StartTimeoutMs, sudo ? ssh.ReadSudoPassword(host) : null);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Could not start the job: {result}");
        }

        var pidText = result.StdOut.Trim().Split('\n')[^1].Trim();
        var pid = int.TryParse(pidText, out var p) ? p : 0;
        return new JobInfo(id, pid > 0 ? JobState.Running : JobState.Dead, null, pid > 0 ? pid : null, 0, name);
    }

    public JobDigest Status(string? host, string id, int digestLines, int? maxBytes)
    {
        var r = ssh.Run(host, BuildStatusScript(Dir(host, id), digestLines), 60_000, null, maxBytes, retryOnConnectionLoss: true);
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

        return new JobDigest(info, tail.TrimEnd('\n'), r.Truncated);
    }

    /// <summary>
    /// Скрипт состояния команды. Живость проверяет <see cref="JobProbe.AliveFunction"/>, а не
    /// `kill -0`: команда могла быть запущена через sudo, и её процесс принадлежит `root`.
    /// </summary>
    internal static string BuildStatusScript(string dir, int digestLines) => string.Join('\n',
    [
        $"d={Q(dir)}",
        "[ -d \"$d\" ] || { echo state=missing; exit 0; }",
        JobProbe.AliveFunction,
        "pid=$(cat \"$d/pid\" 2>/dev/null || true)",
        "rc=''; [ -f \"$d/rc\" ] && rc=$(cat \"$d/rc\")",
        "if [ -n \"$rc\" ]; then st=done",
        $"elif [ -n \"$pid\" ] && {JobProbe.AliveCheck}; then st=running",
        "else st=dead; fi",
        "echo \"state=$st\"",
        "echo \"pid=$pid\"",
        "echo \"rc=$rc\"",
        "echo \"logBytes=$(stat -c%s \"$d/log\" 2>/dev/null || echo 0)\"",
        "[ -f \"$d/meta.json\" ] && echo \"name=$(sed -n 's/.*\"name\": *\"\\([^\"]*\\)\".*/\\1/p' \"$d/meta.json\")\" || true",
        "echo ---tail---",
        // CR → LF: команды вроде borg/rsync обновляют статус в одной строке через '\r'; без этого
        // весь хвост — одна огромная строка, и в дайджест попадало бы её начало (старый статус).
        $"tail -n {digestLines} \"$d/log\" 2>/dev/null | tr '\\r' '\\n' | tail -n {digestLines} || true",
    ]);

    /// <summary>Окно лога по байтовому смещению: отдаём только новые байты (минимум обмена).</summary>
    public LogWindow Tail(string? host, string id, long offset, int? maxBytes)
    {
        var cap = maxBytes ?? ssh.Config.MaxOutputBytes;
        var script = string.Join('\n',
        [
            $"d={Q(Dir(host, id))}",
            "f=\"$d/log\"",
            "[ -f \"$f\" ] || { echo total=0; echo from=0; echo to=0; echo reset=0; echo ---data---; exit 0; }",
            "size=$(stat -c%s \"$f\")",
            $"from={Math.Max(0, offset)}",
            "reset=0",
            // Курсор больше файла = лог обрезали: начинаем сначала и просим клиента сбросить вид.
            "[ \"$from\" -gt \"$size\" ] && { from=0; reset=1; }",
            $"avail=$((size - from)); n=$((avail < {cap} ? avail : {cap}))",
            "echo \"total=$size\"",
            "echo \"from=$from\"",
            "echo \"to=$((from + n))\"",
            "echo \"reset=$reset\"",
            "echo ---data---",
            "tail -c +$((from + 1)) \"$f\" 2>/dev/null | head -c \"$n\"",
        ]);

        var r = ssh.Run(host, script, 60_000, null, cap + 4096, retryOnConnectionLoss: true);
        var (head, body) = JobText.Split(r.StdOut, "---data---");

        // echo после маркера добавляет перевод строки — это не часть лога.
        var data = body.StartsWith('\n') ? body[1..] : body;
        var fields = JobText.ParseKeyValues(head);
        var total = long.TryParse(fields.GetValueOrDefault("total"), out var t) ? t : 0;
        var from = long.TryParse(fields.GetValueOrDefault("from"), out var f) ? f : 0;

        // Смещение считает машина (байты), а не длина строки: иначе курсор «плывёт» на многобайтных символах.
        var to = long.TryParse(fields.GetValueOrDefault("to"), out var x) ? x : from;
        var reset = fields.GetValueOrDefault("reset") == "1";
        return new LogWindow(data, from, to, total, to < total, reset);
    }

    public LogWindow Head(string? host, string id, int lines, int? maxBytes)
    {
        var cap = maxBytes ?? ssh.Config.MaxOutputBytes;
        var script = string.Join('\n',
        [
            $"d={Q(Dir(host, id))}",
            "f=\"$d/log\"",
            "[ -f \"$f\" ] || { echo total=0; echo from=0; echo ---data---; exit 0; }",
            "size=$(stat -c%s \"$f\")",
            "echo \"total=$size\"",
            "echo from=0",
            "echo ---data---",
            $"head -n {lines} \"$f\" 2>/dev/null | tr '\\r' '\\n' | head -n {lines} | head -c {cap}",
        ]);

        var r = ssh.Run(host, script, 60_000, null, cap + 4096, retryOnConnectionLoss: true);
        var (head, body) = JobText.Split(r.StdOut, "---data---");
        var data = body.StartsWith('\n') ? body[1..] : body;
        var fields = JobText.ParseKeyValues(head);
        var total = long.TryParse(fields.GetValueOrDefault("total"), out var t) ? t : 0;
        var shown = Encoding.UTF8.GetByteCount(data);
        return new LogWindow(data, 0, Math.Min(total, shown), total, total > shown);
    }

    /// <summary>Поиск по логу НА МАШИНЕ: тянем только совпадения, а не весь лог.</summary>
    public string Grep(string? host, string id, string pattern, int maxMatches, int context, bool ignoreCase)
    {
        var script = BuildGrepScript(Dir(host, id), pattern, maxMatches, context, ignoreCase);
        return ssh.Run(host, script, 60_000, retryOnConnectionLoss: true).StdOut.TrimEnd('\n');
    }

    /// <summary>Скрипт поиска по логу; маркер «нет совпадений» — общий с ssh_wait (JobText.NoMatches).</summary>
    internal static string BuildGrepScript(string dir, string pattern, int maxMatches, int context, bool ignoreCase)
    {
        var flags = "-n -E" + (ignoreCase ? " -i" : string.Empty) + (context > 0 ? $" -C {context}" : string.Empty);
        return string.Join('\n',
        [
            $"d={Q(dir)}",
            "f=\"$d/log\"",
            "[ -f \"$f\" ] || { echo 'no log'; exit 0; }",
            $"grep {flags} -m {Math.Max(1, maxMatches)} -- {Q(pattern)} \"$f\" 2>/dev/null || echo '{JobText.NoMatches}'",
        ]);
    }

    /// <summary>Остановка команды: убиваем всю группу процессов по PID (setsid сделал её лидером).</summary>
    public string Kill(string? host, string id, bool sudo)
    {
        var script = string.Join('\n',
        [
            $"d={Q(Dir(host, id))}",
            "[ -d \"$d\" ] || { echo missing; exit 0; }",
            "pid=$(cat \"$d/pid\" 2>/dev/null || true)",
            "[ -f \"$d/rc\" ] && { echo already-done; exit 0; }",
            "[ -z \"$pid\" ] && { echo nopid; exit 0; }",
            "kill -TERM -\"$pid\" 2>/dev/null || kill -TERM \"$pid\" 2>/dev/null || true",
            "for i in 1 2 3 4 5; do sleep 1; kill -0 \"$pid\" 2>/dev/null || break; done",
            "if kill -0 \"$pid\" 2>/dev/null; then",
            "  kill -KILL -\"$pid\" 2>/dev/null || kill -KILL \"$pid\" 2>/dev/null || true",
            "  sleep 1",
            "  [ -f \"$d/rc\" ] || echo 137 > \"$d/rc\"",
            "else",
            "  [ -f \"$d/rc\" ] || echo 143 > \"$d/rc\"",
            "fi",
            "if kill -0 \"$pid\" 2>/dev/null; then echo still-alive; else echo killed; fi",
        ]);

        var r = ssh.Run(host, WrapSudo(script, sudo), 30_000, sudo ? ssh.ReadSudoPassword(host) : null);
        return r.StdOut.Trim();
    }

    public IReadOnlyList<JobInfo> List(string? host)
    {
        var r = ssh.Run(host, BuildListScript(StateDir(host)), 60_000, retryOnConnectionLoss: true);
        if (r.ExitCode != 0)
        {
            throw new InvalidOperationException($"ssh_jobs: the command exited with code {r.ExitCode}: {r.StdErr}");
        }

        var list = new List<JobInfo>();
        foreach (var line in r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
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

    /// <summary>Скрипт списка команд. Живость — через <see cref="JobProbe.AliveFunction"/> (см. Status).</summary>
    internal static string BuildListScript(string stateDir) => string.Join('\n',
    [
        JobProbe.AliveFunction,
        $"for d in {Q(stateDir)}/*/; do",
        "  [ -d \"$d\" ] || continue",
        "  id=$(basename \"$d\")",
        "  pid=$(cat \"$d/pid\" 2>/dev/null || true)",
        "  rc=''; [ -f \"$d/rc\" ] && rc=$(cat \"$d/rc\")",
        "  if [ -n \"$rc\" ]; then st=done",
        $"  elif [ -n \"$pid\" ] && {JobProbe.AliveCheck}; then st=running",
        "  else st=dead; fi",
        "  size=$(stat -c%s \"$d/log\" 2>/dev/null || echo 0)",
        "  name=$(sed -n 's/.*\"name\": *\"\\([^\"]*\\)\".*/\\1/p' \"$d/meta.json\" 2>/dev/null)",
        "  started=$(sed -n 's/.*\"startedUtc\": *\"\\([^\"]*\\)\".*/\\1/p' \"$d/meta.json\" 2>/dev/null)",
        // rc пишется в момент завершения — его mtime и есть время окончания.
        "  ended=''; [ -f \"$d/rc\" ] && ended=$(stat -c %Y \"$d/rc\" 2>/dev/null)",
        "  echo \"$id|$st|$rc|$pid|$size|$name|$started|$ended\"",
        "done",
    ]);

    /// <summary>
    /// Удаляет завершённые (и «мертвые») команды старше указанного возраста.
    /// Запущенные команды не трогает никогда. olderThanHours = 0 — снести все завершённые.
    /// </summary>
    public CleanupResult Cleanup(string? host, int olderThanHours)
    {
        var limitMinutes = Math.Max(0, olderThanHours) * 60;
        var r = ssh.Run(host, BuildCleanupScript(StateDir(host), limitMinutes), 180_000);
        if (r.ExitCode != 0)
        {
            throw new InvalidOperationException($"ssh_cleanup: the command exited with code {r.ExitCode}: {r.StdErr}");
        }

        var fields = JobText.ParseKeyValues(r.StdOut);
        return new CleanupResult(
            int.TryParse(fields.GetValueOrDefault("removed"), out var a) ? a : 0,
            int.TryParse(fields.GetValueOrDefault("kept"), out var b) ? b : 0,
            int.TryParse(fields.GetValueOrDefault("failed"), out var c) ? c : 0);
    }

    /// <summary>
    /// Скрипт автоочистки. Живость — через <see cref="JobProbe.AliveFunction"/>: иначе запущенная
    /// sudo-команда (процесс root) считалась завершённой и её каталог удалялся вместе с логом.
    /// </summary>
    internal static string BuildCleanupScript(string stateDir, int limitMinutes) => string.Join('\n',
    [
        JobProbe.AliveFunction,
        "now=$(date +%s)",
        $"limit={limitMinutes}",
        "removed=0; kept=0; failed=0",
        $"for d in {Q(stateDir)}/*/; do",
        "  [ -d \"$d\" ] || continue",
        "  pid=$(cat \"$d/pid\" 2>/dev/null || true)",
        "  rc=''; [ -f \"$d/rc\" ] && rc=$(cat \"$d/rc\")",
        $"  if [ -z \"$rc\" ] && [ -n \"$pid\" ] && {JobProbe.AliveCheck}; then kept=$((kept+1)); continue; fi",
        "  if [ -f \"$d/rc\" ]; then ts=$(stat -c %Y \"$d/rc\"); else ts=$(stat -c %Y \"$d\"); fi",
        "  age=$(( (now - ts) / 60 ))",
        "  if [ \"$age\" -ge \"$limit\" ]; then",
        "    if rm -rf \"$d\" 2>/dev/null; then removed=$((removed+1)); else failed=$((failed+1)); fi",
        "  else kept=$((kept+1)); fi",
        "done",
        "echo \"removed=$removed\"",
        "echo \"kept=$kept\"",
        "echo \"failed=$failed\"",
    ]);

    /// <summary>
    /// Удаляет перечисленные команды. Запущенные не трогает никогда (они попадают в kept).
    /// Идентификаторы проверяются тем же правилом, что и путь (Dir) — некорректный просто пропускаем.
    /// </summary>
    public CleanupResult Remove(string? host, IReadOnlyList<string> ids)
    {
        var safe = new List<string>();
        foreach (var id in ids)
        {
            if (JobPaths.IsSafeId(id))
            {
                safe.Add(id);
            }
        }

        if (safe.Count == 0)
        {
            return new CleanupResult(0, 0);
        }

        var script = BuildRemoveScript(StateDir(host), safe);
        var r = ssh.Run(host, script, 60_000);
        if (r.ExitCode != 0)
        {
            throw new InvalidOperationException($"ssh_delete: the command exited with code {r.ExitCode}: {r.StdErr}");
        }

        var fields = JobText.ParseKeyValues(r.StdOut);
        return new CleanupResult(
            int.TryParse(fields.GetValueOrDefault("removed"), out var a) ? a : 0,
            int.TryParse(fields.GetValueOrDefault("kept"), out var b) ? b : 0,
            int.TryParse(fields.GetValueOrDefault("failed"), out var c) ? c : 0);
    }

    /// <summary>Скрипт удаления выбранных команд; живые (в т.ч. sudo) не трогает — см. <see cref="JobProbe"/>.</summary>
    internal static string BuildRemoveScript(string stateDir, IReadOnlyList<string> ids) => string.Join('\n',
    [
        JobProbe.AliveFunction,
        "removed=0; kept=0; failed=0",
        $"for id in {string.Join(' ', ids.Select(Q))}; do",
        $"  d={Q(stateDir)}/\"$id\"",
        "  [ -d \"$d\" ] || continue",
        "  pid=$(cat \"$d/pid\" 2>/dev/null || true)",
        "  rc=''; [ -f \"$d/rc\" ] && rc=$(cat \"$d/rc\")",
        $"  if [ -z \"$rc\" ] && [ -n \"$pid\" ] && {JobProbe.AliveCheck}; then kept=$((kept+1)); continue; fi",
        "  if rm -rf \"$d\" 2>/dev/null; then removed=$((removed+1)); else failed=$((failed+1)); fi",
        "done",
        "echo \"removed=$removed\"",
        "echo \"kept=$kept\"",
        "echo \"failed=$failed\"",
    ]);

    private static string Q(string s) => SshExecutor.ShellQuote(s);

    /// <summary>Обернуть скрипт в sudo, когда команда запускалась от root (пароль подаётся в stdin).</summary>
    private static string WrapSudo(string script, bool sudo)
        => sudo ? $"sudo -S -p '' bash -c {Q(script)}" : script;
}
