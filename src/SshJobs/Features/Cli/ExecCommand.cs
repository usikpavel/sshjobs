using SshJobs.Features.Ssh;

namespace SshJobs.Features.Cli;

/// <summary>
/// CLI-режим <c>sshjobs exec</c>: выполнить команду на машине без MCP-сервера.
/// Использует тот же <see cref="SshExecutor"/> и конфиг, что и сервер; stdout/stderr и код возврата —
/// как у удалённой команды.
/// </summary>
public static class ExecCommand
{
    public const int DefaultTimeoutSeconds = 120;

    /// <summary>
    /// Команда для удалённого bash. Для sudo пароль подаётся в stdin, поэтому sudo запускается
    /// с <c>-S -p ''</c>, а сама команда — через вложенный <c>bash -lc</c>.
    /// </summary>
    public static string BuildRemoteCommand(string command, bool sudo)
        => sudo ? $"sudo -S -p '' bash -lc {SshExecutor.ShellQuote(command)}" : command;

    public static int Run(JobsConfig cfg, string command, string? host, int timeoutSeconds, bool sudo)
    {
        var limit = Math.Clamp(timeoutSeconds <= 0 ? DefaultTimeoutSeconds : timeoutSeconds, 1, 3600);

        if (cfg.ResolveHost(host).IsWindows)
        {
            if (sudo)
            {
                throw new InvalidOperationException(
                    "sudo is not supported on Windows: commands already run under an account with the required rights");
            }

            using var windowsSsh = new SshExecutor(cfg);
            var windowsResult = windowsSsh.Run(host, command, limit * 1000);
            Print(windowsResult);
            return windowsResult.ExitCode;
        }

        using var ssh = new SshExecutor(cfg);

        var stdin = sudo ? ssh.ReadSudoPassword(host) : null;
        var result = ssh.Run(host, BuildRemoteCommand(command, sudo), limit * 1000, stdin);
        Print(result);
        return result.ExitCode;
    }

    private static void Print(ExecResult result)
    {
        Console.Out.Write(result.StdOut);
        Console.Error.Write(result.StdErr);
        if (result.Truncated)
        {
            Console.Error.WriteLine("... (output truncated; see maxOutputBytes in hosts.json)");
        }
    }
}
