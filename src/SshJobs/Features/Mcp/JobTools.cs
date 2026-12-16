using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using SshJobs.Features.Jobs;
using SshJobs.Features.Ssh;

namespace SshJobs.Features.Mcp;

[McpServerToolType]
public sealed class JobTools(SshExecutor ssh, JobStore jobs)
{
    /// <summary>
    /// Потолок одного блокирующего вызова MCP, секунд. Клиент Comate по умолчанию ждёт ответ 30 с
    /// (переопределяется полем `timeout` в `.comate/mcp.json`); сервер не должен ждать дольше
    /// 180 с, иначе клиент оборвёт запрос, а транспорт Streamable HTTP может закрыться целиком.
    /// </summary>
    internal const int MaxBlockingSeconds = 180;

    /// <summary>Действующий таймаут ожидания: значение по умолчанию, если не задано, и потолок 180 с.</summary>
    internal static int EffectiveTimeout(int requested, int fallback)
        => Math.Clamp(requested <= 0 ? fallback : requested, 1, MaxBlockingSeconds);

    /// <summary>
    /// Ждать выполнения условия не дольше limit. Отмена запроса клиентом прекращает ожидание
    /// сразу: иначе сервер продолжает опрашивать команду и отвечает в уже закрытое соединение.
    /// </summary>
    internal static void WaitFor(Func<bool> done, TimeSpan limit, TimeSpan pollInterval, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + limit;
        while (!done())
        {
            if (DateTime.UtcNow >= deadline)
            {
                return;
            }

            if (cancellationToken.WaitHandle.WaitOne(pollInterval))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    [McpServerTool(Name = "ssh_exec")]
    [Description("Run a short command on the host and return its output. The command is recorded in the job " +
                 "registry (visible in the dashboard) just like ssh_start; waits for completion no longer than " +
                 "the timeout. For long commands use ssh_start and poll ssh_status/ssh_tail.")]
    public string Exec(
        [Description("Command; bash on Linux, PowerShell on Windows")] string command,
        [Description("Short human name: what the command does (do not repeat the command)")] string? name = null,
        [Description("Host from hosts.json; defaultHost by default")] string? host = null,
        [Description("Wait timeout, seconds (120 by default, 180 maximum)")] int timeoutSeconds = 120,
        CancellationToken cancellationToken = default)
    {
        var limit = EffectiveTimeout(timeoutSeconds, 120);
        cancellationToken.ThrowIfCancellationRequested();
        JobInfo job;
        try
        {
            job = jobs.Start(host, command, sudo: false, name: name);
        }
        catch (InvalidOperationException ex)
        {
            return $"error: {ex.Message}";
        }

        WaitFor(
            () => jobs.Status(host, job.Id, 0).Info.State is JobState.Done or JobState.Dead or JobState.Missing,
            TimeSpan.FromSeconds(limit),
            TimeSpan.FromMilliseconds(200),
            cancellationToken);

        var digest = jobs.Status(host, job.Id, 0);
        var log = jobs.Tail(host, job.Id, 0, ssh.Config.MaxOutputBytes);

        var sb = new StringBuilder();
        sb.Append("job_id: ").Append(job.Id).Append('\n');
        sb.Append("state: ").Append(digest.Info.State.ToString().ToLowerInvariant())
          .Append(", rc: ").Append(digest.Info.ExitCode?.ToString() ?? "-").Append('\n');
        sb.Append(log.Text);
        if (log.Truncated) { sb.Append("\n(output truncated — the full log is in the dashboard/ssh_tail)\n"); }
        return sb.ToString();
    }

    [McpServerTool(Name = "ssh_hosts")]
    [Description("Show hosts from hosts.json and the default host.")]
    public string Hosts()
        => $"defaultHost: {ssh.Config.DefaultHost}\nhosts: {string.Join(", ", ssh.Config.Hosts.Keys)}";

    [McpServerTool(Name = "ssh_start")]
    [Description("Start a long command on the host in the background (detached, survives an SSH disconnect). " +
                 "Returns job_id for ssh_status/ssh_tail/ssh_wait.")]
    public string Start(
        [Description("Command; bash on Linux, PowerShell on Windows")] string command,
        [Description("Job name (for convenience)")] string? name = null,
        [Description("Host from hosts.json")] string? host = null,
        [Description("Run through sudo")] bool sudo = false)
    {
        try
        {
            var job = jobs.Start(host, command, sudo, name);
            return $"job_id: {job.Id}\nstate: {job.State.ToString().ToLowerInvariant()}\npid: {job.Pid}";
        }
        catch (InvalidOperationException ex)
        {
            // sudo на Windows и подобные ошибки — не падение инструмента, а понятный текст.
            return $"error: {ex.Message}";
        }
    }

    [McpServerTool(Name = "ssh_status")]
    [Description("Job digest: state, exit code, pid, log size and the last lines. The primary call for " +
                 "monitoring — it does not pull the whole log.")]
    public string Status(
        [Description("Job identifier")] string jobId,
        [Description("How many last log lines to show (20 by default)")] int digestLines = 20,
        [Description("Host from hosts.json")] string? host = null)
        => Describe(jobs.Status(host, jobId, digestLines));

    [McpServerTool(Name = "ssh_tail")]
    [Description("A log window by byte offset: returns only new bytes and nextOffset (the monitoring cursor).")]
    public string Tail(
        [Description("Job identifier")] string jobId,
        [Description("Byte to read from (nextOffset from the previous call; 0 — from the start)")] long offset = 0,
        [Description("Maximum bytes to return")] int maxBytes = 8192,
        [Description("Host from hosts.json")] string? host = null)
    {
        var w = jobs.Tail(host, jobId, offset, maxBytes <= 0 ? 8192 : maxBytes);
        var sb = new StringBuilder();
        sb.Append($"log: bytes {w.From}..{w.To} of {w.Total}; nextOffset={w.To}\n");
        if (w.Truncated)
        {
            sb.Append("(more data — call again with nextOffset)\n");
        }

        sb.Append(w.Text);
        return sb.ToString();
    }

    [McpServerTool(Name = "ssh_head")]
    [Description("The first lines of the job log (what it did at the start).")]
    public string Head(
        [Description("Job identifier")] string jobId,
        [Description("How many first lines (40 by default)")] int lines = 40,
        [Description("Host from hosts.json")] string? host = null)
    {
        var w = jobs.Head(host, jobId, lines);
        return $"log: bytes 0..{w.To} of {w.Total}\n{w.Text}";
    }

    [McpServerTool(Name = "ssh_grep")]
    [Description("Search the job log ON THE HOST — only matches are returned (the whole log is not pulled).")]
    public string Grep(
        [Description("Job identifier")] string jobId,
        [Description("Regular expression (grep -E)")] string pattern,
        [Description("Maximum output lines (50 by default)")] int maxMatches = 50,
        [Description("How many context lines around a match")] int context = 0,
        [Description("Ignore case")] bool ignoreCase = false,
        [Description("Host from hosts.json")] string? host = null)
        => jobs.Grep(host, jobId, pattern, maxMatches <= 0 ? 50 : maxMatches, context, ignoreCase);

    [McpServerTool(Name = "ssh_wait")]
    [Description("Bounded wait for the job: returns when the job finishes, the timeout expires, or the log " +
                 "matches `until`. Replaces blind waiting.")]
    public string Wait(
        [Description("Job identifier")] string jobId,
        [Description("How many seconds to wait at most (60 by default, 180 maximum)")] int timeoutSeconds = 60,
        [Description("Regular expression: return earlier if it appears in the log")] string? until = null,
        [Description("Host from hosts.json")] string? host = null,
        CancellationToken cancellationToken = default)
    {
        var limit = EffectiveTimeout(timeoutSeconds, 60);
        var deadline = DateTime.UtcNow.AddSeconds(limit);
        var reason = "timeout";

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var digest = jobs.Status(host, jobId, 10);
            if (digest.Info.State is JobState.Done or JobState.Dead or JobState.Missing)
            {
                reason = digest.Info.State.ToString().ToLowerInvariant();
                break;
            }

            if (!string.IsNullOrEmpty(until))
            {
                var hits = jobs.Grep(host, jobId, until, 1);
                if (!hits.Contains(JobText.NoMatches))
                {
                    reason = "matched";
                    break;
                }
            }

            if (DateTime.UtcNow >= deadline)
            {
                break;
            }

            if (cancellationToken.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(1500)))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        return $"wait: {reason} ({limit} s)\n" + Describe(jobs.Status(host, jobId, 20));
    }

    [McpServerTool(Name = "ssh_kill")]
    [Description("Stop the job: kills the whole process group and confirms that there are no leftovers.")]
    public string Kill(
        [Description("Job identifier")] string jobId,
        [Description("The job was started through sudo (kill it through sudo then)")] bool sudo = false,
        [Description("Host from hosts.json")] string? host = null)
        => $"kill: {jobs.Kill(host, jobId, sudo)}";

    [McpServerTool(Name = "ssh_cleanup")]
    [Description("Delete completed jobs older than N hours (running ones are kept). " +
                 "olderThanHours = 0 — remove all completed.")]
    public string Cleanup(
        [Description("Age in hours; negative — take it from the config (retentionHours)")] int olderThanHours = -1,
        [Description("Host from hosts.json")] string? host = null)
    {
        var hours = olderThanHours < 0 ? ssh.Config.RetentionHours : olderThanHours;
        var r = jobs.Cleanup(host, hours);
        return $"removed: {r.Removed}, kept: {r.Kept}" +
               (r.Failed > 0 ? $", failed to remove: {r.Failed}" : string.Empty) +
               $" (threshold: {hours} h)";
    }

    [McpServerTool(Name = "ssh_jobs")]
    [Description("List jobs with brief statuses.")]
    public string List([Description("Host from hosts.json")] string? host = null)
    {
        var list = jobs.List(host);
        if (list.Count == 0)
        {
            return "no jobs";
        }

        var sb = new StringBuilder();
        foreach (var j in list)
        {
            sb.Append(j.Id).Append("  ").Append(j.State.ToString().ToLowerInvariant())
              .Append("  rc=").Append(j.ExitCode?.ToString() ?? "-")
              .Append("  log=").Append(j.LogBytes).Append("B");
            if (j.Name is not null)
            {
                sb.Append("  ").Append(j.Name);
            }

            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static string Describe(JobDigest d)
    {
        var sb = new StringBuilder();
        sb.Append("state: ").Append(d.Info.State.ToString().ToLowerInvariant())
          .Append(", rc: ").Append(d.Info.ExitCode?.ToString() ?? "-")
          .Append(", pid: ").Append(d.Info.Pid?.ToString() ?? "-")
          .Append(", log: ").Append(d.Info.LogBytes).Append(" B\n");

        if (d.Info.Name is not null)
        {
            sb.Append("name: ").Append(d.Info.Name).Append('\n');
        }

        if (d.Tail.Length > 0)
        {
            sb.Append("--- last lines ---\n").Append(d.Tail).Append('\n');
        }

        if (d.Truncated)
        {
            sb.Append("(digest truncated)\n");
        }

        return sb.ToString();
    }
}
