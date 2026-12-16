using System.CommandLine;
using System.Text;
using SshJobs.Features.Diagnostics;
using SshJobs.Features.Server;
using SshJobs.Features.Ssh;

namespace SshJobs.Features.Cli;

/// <summary>
/// Единственная точка разбора аргументов sshjobs. Подкоманды:
/// <c>exec</c>, <c>selftest</c>, <c>selftest-jobs</c>, <c>selftest-logcap</c>, <c>selftest-cr</c>.
/// Без подкоманды запускается MCP-сервер — это поведение по умолчанию для run.cmd и задачи VS Code.
/// </summary>
public static class CliApp
{
    public static async Task<int> RunAsync(string[] args)
    {
        // В Windows-консоли по умолчанию OEM-кодировка — русский текст в help/логах иначе ломается.
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
            // Консоли может не быть (detached-запуск) — это не повод падать.
        }

        try
        {
            // Свой обработчик ошибок: без стектрейса и с понятным текстом.
            var invocation = new InvocationConfiguration { EnableDefaultExceptionHandler = false };
            return await BuildRootCommand().Parse(args).InvokeAsync(invocation, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"sshjobs: {ex.Message}");
            return 2;
        }
    }

    internal static RootCommand BuildRootCommand()
    {
        var config = new Option<string?>("--config", "-c")
        {
            Description = "Path to hosts.json (otherwise SSHJOBS_CONFIG, or ~/.sshjobs/hosts.json).",
            Recursive = true,
        };
        var port = new Option<int?>("--port", "-p")
        {
            Description = "HTTP/MCP port (otherwise SSHJOBS_PORT or 9179).",
        };
        var exitWith = new Option<int?>("--exit-with")
        {
            Description = "Exit together with process <pid> (otherwise SSHJOBS_EXIT_WITH).",
        };
        var mcpConfig = new Option<string?>("--mcp-config")
        {
            Description = "Path to .comate/mcp.json for self-nudge (otherwise SSHJOBS_MCP_CONFIG or <current directory>/.comate/mcp.json).",
            Recursive = true,
        };

        var root = new RootCommand("sshjobs — MCP server, CLI and web UI for long-running SSH jobs");
        root.Options.Add(config);
        root.Options.Add(port);
        root.Options.Add(exitWith);
        root.Options.Add(mcpConfig);

        root.SetAction(async (parseResult, ct) =>
        {
            var options = CliSettings.ResolveServer(parseResult, config, port, exitWith, mcpConfig);
            return await ServerHost.RunAsync(options, ct);
        });

        root.Subcommands.Add(CreateSelfTestCommand(
            "selftest", "Check the SSH connection and basic commands.", config, SelfTests.Basic));
        root.Subcommands.Add(CreateSelfTestCommand(
            "selftest-jobs", "Check the job lifecycle: start → status → tail → grep → wait → kill.", config, SelfTests.Jobs));
        root.Subcommands.Add(CreateSelfTestCommand(
            "selftest-logcap", "Check trimming of a large log.", config, SelfTests.LogCap));
        root.Subcommands.Add(CreateSelfTestCommand(
            "selftest-cr", "Check collapsing of carriage-return redraws.", config, SelfTests.Cr));

        root.Subcommands.Add(CreateExecCommand(config));

        return root;
    }

    private static Command CreateExecCommand(Option<string?> config)
    {
        var host = new Option<string?>("--host", "-H")
        {
            Description = "Host from hosts.json (defaultHost by default).",
        };
        var timeout = new Option<int>("--timeout", "-t")
        {
            Description = "Execution timeout, seconds (120 by default).",
            DefaultValueFactory = _ => ExecCommand.DefaultTimeoutSeconds,
        };
        var sudo = new Option<bool>("--sudo")
        {
            Description = "Run through sudo (the password is taken from hosts.json).",
        };
        var commandText = new Argument<string>("command")
        {
            Description = "Command; executed through bash -lc.",
        };

        var command = new Command("exec", "Run a command on the host without the MCP server (emergency/script mode).");
        command.Options.Add(host);
        command.Options.Add(timeout);
        command.Options.Add(sudo);
        command.Arguments.Add(commandText);
        command.SetAction(parseResult => ExecCommand.Run(
            CliSettings.LoadConfig(parseResult, config),
            parseResult.GetValue(commandText) ?? string.Empty,
            parseResult.GetValue(host),
            parseResult.GetValue(timeout),
            parseResult.GetValue(sudo)));

        return command;
    }

    private static Command CreateSelfTestCommand(
        string name,
        string description,
        Option<string?> config,
        Func<JobsConfig, int> run)
    {
        var command = new Command(name, description);
        command.SetAction(parseResult => run(CliSettings.LoadConfig(parseResult, config)));
        return command;
    }
}
