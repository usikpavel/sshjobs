using Renci.SshNet.Common;
using SshJobs.Features.Jobs;
using SshJobs.Features.Mcp;
using SshJobs.Features.Ssh;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

/// <summary>
/// Таймаут старта команды не должен выглядеть как падение инструмента: под нагрузкой WMI и
/// powershell.exe не укладывались в 30 с (задача 036). Ошибка — читаемый текст с подсказкой
/// ssh_jobs; таймаут старта один для ssh_exec и ssh_start и берётся из конфига.
/// </summary>
public sealed class JobStoreStartTests
{
    [Test]
    public async Task Default_Start_Timeout_Is_At_Least_60_Seconds()
    {
        var cfg = new JobsConfig();

        await Assert.That(cfg.StartTimeoutSeconds).IsGreaterThanOrEqualTo(60);
        await Assert.That(cfg.StartTimeoutMs).IsEqualTo(cfg.StartTimeoutSeconds * 1000);
    }

    [Test]
    public async Task Timeout_Start_Returns_Readable_Error_For_Exec_And_Start()
    {
        var cfg = TestConfig();
        using var ssh = new ThrowingExecutor(cfg);
        var tools = new JobTools(ssh, new JobStore(ssh));

        var exec = tools.Exec("hostname", name: "тест");
        var start = tools.Start("hostname", name: "тест");

        foreach (var text in new[] { exec, start })
        {
            await Assert.That(text).Contains("error: ");
            await Assert.That(text).Contains("start did not complete within 90 s");
            await Assert.That(text).Contains("ssh_jobs");
            await Assert.That(text).Contains("the command may have been created");
        }
    }

    [Test]
    public async Task Windows_And_Linux_Start_Use_Configured_Timeout()
    {
        var cfg = TestConfig();
        cfg.StartTimeoutSeconds = 75;
        cfg.Hosts["linux"] = new HostConfig { Host = "10.0.0.2", Platform = "linux" };
        using var ssh = new ThrowingExecutor(cfg);
        var store = new JobStore(ssh);

        var windowsError = StartError(store, null);
        await Assert.That(ssh.TimeoutMs).IsEqualTo(75_000);
        await Assert.That(windowsError.Message).Contains("75");
        await Assert.That(windowsError.InnerException is SshOperationTimeoutException).IsTrue();

        ssh.TimeoutMs = null;
        var linuxError = StartError(store, "linux");
        await Assert.That(ssh.TimeoutMs).IsEqualTo(75_000);
        await Assert.That(linuxError.Message).Contains("75");
    }

    private static InvalidOperationException StartError(JobStore store, string? host)
    {
        try
        {
            store.Start(host, "hostname");
        }
        catch (InvalidOperationException ex)
        {
            return ex;
        }

        throw new InvalidOperationException("ожидалась понятная ошибка старта");
    }

    private static JobsConfig TestConfig()
    {
        var cfg = new JobsConfig { DefaultHost = "windows" };
        cfg.Hosts["windows"] = new HostConfig { Host = "10.0.0.1", Platform = "windows" };
        return cfg;
    }

    /// <summary>Подмена SSH без сети: запоминает таймаут старта и бросает таймаут SSH.NET.</summary>
    private sealed class ThrowingExecutor(JobsConfig cfg) : SshExecutor(cfg)
    {
        public int? TimeoutMs { get; set; }

        public override ExecResult Run(
            string? host,
            string command,
            int timeoutMs,
            string? stdin,
            int? maxBytes,
            bool retryOnConnectionLoss,
            bool reuseConnection)
        {
            TimeoutMs = timeoutMs;
            throw new SshOperationTimeoutException(
                $"Command '{command}' timed out. (CommandTimeout: 00:00:{timeoutMs / 1000:00}).");
        }
    }
}
