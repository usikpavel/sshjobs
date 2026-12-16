namespace SshJobs.Features.Jobs;

public enum JobState
{
    Running,
    Done,
    Dead,
    Missing,
}

public sealed record JobInfo(
    string Id,
    JobState State,
    int? ExitCode,
    int? Pid,
    long LogBytes,
    string? Name = null,
    string? StartedUtc = null,
    long? EndedEpoch = null);

public sealed record JobDigest(
    JobInfo Info,
    string Tail,
    bool Truncated);

public sealed record LogWindow(
    string Text,
    long From,
    long To,
    long Total,
    bool Truncated,
    bool Reset = false);

public sealed record CleanupResult(int Removed, int Kept, int Failed = 0);
