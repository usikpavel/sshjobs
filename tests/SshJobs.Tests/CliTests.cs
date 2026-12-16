using SshJobs.Features.Cli;
using SshJobs.Features.Ssh;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

/// <summary>
/// Тесты разбора аргументов и чистой логики CLI. Сеть и SSH здесь не нужны —
/// это unit-тесты, а не самопроверки selftest-*.
/// </summary>
[NotInParallel]
public sealed class CliTests
{
    [Test]
    public async Task Port_Explicit_Wins()
    {
        await Assert.That(CliSettings.ResolvePort(12345)).IsEqualTo(12345);
    }

    [Test]
    public async Task Port_Default_When_Not_Set()
    {
        var old = Environment.GetEnvironmentVariable("SSHJOBS_PORT");
        Environment.SetEnvironmentVariable("SSHJOBS_PORT", null);
        try
        {
            await Assert.That(CliSettings.ResolvePort(null)).IsEqualTo(CliSettings.DefaultPort);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSHJOBS_PORT", old);
        }
    }

    [Test]
    public async Task Port_Invalid_Throws()
    {
        await Assert.That(() => CliSettings.ResolvePort(70000)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Port_Env_Used_When_No_Argument()
    {
        var old = Environment.GetEnvironmentVariable("SSHJOBS_PORT");
        Environment.SetEnvironmentVariable("SSHJOBS_PORT", "12345");
        try
        {
            await Assert.That(CliSettings.ResolvePort(null)).IsEqualTo(12345);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSHJOBS_PORT", old);
        }
    }

    [Test]
    public async Task ExitWith_Explicit_Wins()
    {
        await Assert.That(CliSettings.ResolveExitWith(42)).IsEqualTo((int?)42);
    }

    [Test]
    public async Task ExitWith_Invalid_Env_Is_Null()
    {
        var old = Environment.GetEnvironmentVariable("SSHJOBS_EXIT_WITH");
        Environment.SetEnvironmentVariable("SSHJOBS_EXIT_WITH", "not-a-pid");
        try
        {
            await Assert.That(CliSettings.ResolveExitWith(null)).IsNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSHJOBS_EXIT_WITH", old);
        }
    }

    [Test]
    public async Task Config_Explicit_Existing_Is_Resolved()
    {
        var path = Path.GetTempFileName();
        try
        {
            await Assert.That(CliSettings.ResolveConfigPath(path)).IsEqualTo(Path.GetFullPath(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task Config_Explicit_Missing_Throws()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        await Assert.That(() => CliSettings.ResolveConfigPath(path)).Throws<FileNotFoundException>();
    }

    [Test]
    public async Task Parser_Allows_Selftest_With_Config()
    {
        var path = Path.GetTempFileName();
        try
        {
            var result = CliApp.BuildRootCommand().Parse(new[] { "selftest", "--config", path });
            await Assert.That(result.Errors).IsEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task Parser_Rejects_Server_Option_On_Selftest()
    {
        var result = CliApp.BuildRootCommand().Parse(new[] { "selftest", "--port", "12345" });
        await Assert.That(result.Errors).IsNotEmpty();
    }

    [Test]
    public async Task ShellQuote_Escapes_Single_Quote()
    {
        await Assert.That(SshExecutor.ShellQuote("a'b")).IsEqualTo("'a'\\''b'");
    }

    [Test]
    public async Task Parser_Allows_Exec_With_Options()
    {
        var path = Path.GetTempFileName();
        try
        {
            var result = CliApp.BuildRootCommand().Parse(new[]
            {
                "exec", "--config", path, "--host", "e480", "--timeout", "30", "--sudo", "hostname",
            });
            await Assert.That(result.Errors).IsEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task Parser_Requires_Exec_Command()
    {
        var result = CliApp.BuildRootCommand().Parse(new[] { "exec" });
        await Assert.That(result.Errors).IsNotEmpty();
    }

    [Test]
    public async Task Exec_BuildRemoteCommand_Without_Sudo()
    {
        await Assert.That(ExecCommand.BuildRemoteCommand("hostname", false)).IsEqualTo("hostname");
    }

    [Test]
    public async Task Exec_BuildRemoteCommand_With_Sudo_Wraps_Command()
    {
        var command = ExecCommand.BuildRemoteCommand("echo 'привет'", true);
        await Assert.That(command).Contains("sudo -S -p '' bash -lc");
        await Assert.That(command).Contains("echo");
    }
}
