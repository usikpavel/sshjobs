using System.Text.Json;
using SshJobs.Features.Ssh;

namespace SshJobs.Features.Jobs;

/// <summary>
/// Точка входа в реестр команд для MCP, дашборда и самопроверок. Backend выбирается по platform
/// хоста из hosts.json: linux — bash/setsid/proc, windows — PowerShell/WMI. Сигнатуры и формат
/// ответов не зависят от платформы (задача 005).
/// </summary>
public sealed class JobStore
{
    private readonly SshExecutor _ssh;
    private readonly LinuxJobsBackend _linux;
    private readonly WindowsJobsBackend _windows;

    public JobStore(SshExecutor ssh)
    {
        _ssh = ssh;
        _linux = new LinuxJobsBackend(ssh);
        _windows = new WindowsJobsBackend(ssh);
    }

    /// <summary>
    /// Как пишется `meta.json`. Кириллица должна попадать в файл как есть, а не как `\uXXXX`:
    /// имя и хвост команды вытаскиваются из `meta.json` через `sed` (см. Linux-backend), и
    /// экранированный текст иначе уезжает в дашборд буквально — `\u0418\u043D…` вместо «Инвентаризация…».
    /// </summary>
    internal static JsonSerializerOptions MetaJson => JobMeta.Json;

    private IJobsBackend BackendFor(string? host)
        => _ssh.Config.ResolveHost(host).IsWindows ? _windows : _linux;

    public string? Meta(string? host, string id) => BackendFor(host).Meta(host, id);

    public JobInfo Start(string? host, string command, bool sudo = false, string? name = null)
        => BackendFor(host).Start(host, command, sudo, name);

    public JobDigest Status(string? host, string id, int digestLines = 20, int? maxBytes = null)
        => BackendFor(host).Status(host, id, digestLines, maxBytes);

    public LogWindow Tail(string? host, string id, long offset = 0, int? maxBytes = null)
        => BackendFor(host).Tail(host, id, offset, maxBytes);

    public LogWindow Head(string? host, string id, int lines = 40, int? maxBytes = null)
        => BackendFor(host).Head(host, id, lines, maxBytes);

    public string Grep(string? host, string id, string pattern, int maxMatches = 50, int context = 0, bool ignoreCase = false)
        => BackendFor(host).Grep(host, id, pattern, maxMatches, context, ignoreCase);

    public string Kill(string? host, string id, bool sudo)
        => BackendFor(host).Kill(host, id, sudo);

    public IReadOnlyList<JobInfo> List(string? host) => BackendFor(host).List(host);

    public CleanupResult Cleanup(string? host, int olderThanHours)
        => BackendFor(host).Cleanup(host, olderThanHours);

    public CleanupResult Remove(string? host, IReadOnlyList<string> ids)
        => BackendFor(host).Remove(host, ids);

    // Старые тесты проверяют Linux-скрипты через JobStore — оставляем совместимые точки входа.
    internal static string BuildStatusScript(string dir, int digestLines)
        => LinuxJobsBackend.BuildStatusScript(dir, digestLines);

    internal static string BuildListScript(string stateDir) => LinuxJobsBackend.BuildListScript(stateDir);

    internal static string BuildCleanupScript(string stateDir, int limitMinutes)
        => LinuxJobsBackend.BuildCleanupScript(stateDir, limitMinutes);

    internal static string BuildRemoveScript(string stateDir, IReadOnlyList<string> ids)
        => LinuxJobsBackend.BuildRemoveScript(stateDir, ids);
}
