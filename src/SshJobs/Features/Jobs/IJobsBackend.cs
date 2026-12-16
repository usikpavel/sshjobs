namespace SshJobs.Features.Jobs;

/// <summary>Реестр команд на машине: Linux-скрипты или Windows PowerShell. Выбор — по platform хоста.</summary>
internal interface IJobsBackend
{
    string? Meta(string? host, string id);
    JobInfo Start(string? host, string command, bool sudo, string? name);
    JobDigest Status(string? host, string id, int digestLines, int? maxBytes);
    LogWindow Tail(string? host, string id, long offset, int? maxBytes);
    LogWindow Head(string? host, string id, int lines, int? maxBytes);
    string Grep(string? host, string id, string pattern, int maxMatches, int context, bool ignoreCase);
    string Kill(string? host, string id, bool sudo);
    IReadOnlyList<JobInfo> List(string? host);
    CleanupResult Cleanup(string? host, int olderThanHours);
    CleanupResult Remove(string? host, IReadOnlyList<string> ids);
}
