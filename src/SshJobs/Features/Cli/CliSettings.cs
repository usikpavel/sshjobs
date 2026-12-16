using System.CommandLine;
using SshJobs.Features.Server;
using SshJobs.Features.Ssh;

namespace SshJobs.Features.Cli;

/// <summary>
/// Нормализация аргументов CLI: где конфиг, какой порт, с каким pid завершаться.
/// Приоритет: аргумент командной строки → переменная окружения → значение по умолчанию.
/// </summary>
public static class CliSettings
{
    public const int DefaultPort = 9222;

    /// <summary>Путь по умолчанию: ~/.sshjobs/hosts.json.</summary>
    public static string DefaultConfigPath
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sshjobs", "hosts.json");

    public static ServerOptions ResolveServer(
        ParseResult result,
        Option<string?> config,
        Option<int?> port,
        Option<int?> exitWith,
        Option<string?> mcpConfig)
        => new(
            ResolveConfigPath(result.GetValue(config)),
            ResolvePort(result.GetValue(port)),
            ResolveExitWith(result.GetValue(exitWith)),
            ResolveMcpConfigPath(result.GetValue(mcpConfig)));

    public static JobsConfig LoadConfig(ParseResult result, Option<string?> config)
        => JobsConfig.Load(ResolveConfigPath(result.GetValue(config)));

    public static string ResolveConfigPath(string? fromArgs)
    {
        if (!string.IsNullOrWhiteSpace(fromArgs))
        {
            return File.Exists(fromArgs)
                ? Path.GetFullPath(fromArgs)
                : throw new FileNotFoundException($"Config file not found: {fromArgs}");
        }

        var env = Environment.GetEnvironmentVariable("SSHJOBS_CONFIG");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
        {
            return Path.GetFullPath(env);
        }

        if (File.Exists(DefaultConfigPath))
        {
            return DefaultConfigPath;
        }

        throw new FileNotFoundException(
            $"hosts.json not found. Set --config or SSHJOBS_CONFIG, or create {DefaultConfigPath}.");
    }

    public static string? ResolveMcpConfigPath(string? fromArgs)
    {
        var raw = fromArgs;
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = Environment.GetEnvironmentVariable("SSHJOBS_MCP_CONFIG");
        }

        return string.IsNullOrWhiteSpace(raw) ? null : Path.GetFullPath(raw);
    }

    public static int ResolvePort(int? fromArgs)
    {
        var raw = fromArgs?.ToString() ?? Environment.GetEnvironmentVariable("SSHJOBS_PORT");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultPort;
        }

        return int.TryParse(raw, out var port) && port is >= 1 and <= 65535
            ? port
            : throw new InvalidOperationException($"Invalid port: '{raw}' (expected 1..65535)");
    }

    public static int? ResolveExitWith(int? fromArgs)
    {
        if (fromArgs is > 0)
        {
            return fromArgs;
        }

        return int.TryParse(Environment.GetEnvironmentVariable("SSHJOBS_EXIT_WITH"), out var pid) && pid > 0
            ? pid
            : null;
    }
}
