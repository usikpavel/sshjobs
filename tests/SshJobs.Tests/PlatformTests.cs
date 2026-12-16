using SshJobs.Features.Cli;
using SshJobs.Features.Jobs;
using SshJobs.Features.Ssh;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

/// <summary>Платформа хоста выбирает backend; по умолчанию — linux, чтобы старые конфиги не меняли поведение.</summary>
public sealed class PlatformTests
{
    [Test]
    public async Task Host_Defaults_To_Linux()
    {
        var host = new HostConfig();
        await Assert.That(host.Platform).IsEqualTo("linux");
        await Assert.That(host.IsWindows).IsFalse();
    }

    [Test]
    public async Task Windows_Platform_Is_Case_Insensitive()
    {
        var host = new HostConfig { Platform = "WINDOWS" };
        await Assert.That(host.IsWindows).IsTrue();
    }

    [Test]
    public async Task Unknown_Platform_Is_Rejected()
    {
        var cfg = new JobsConfig { DefaultHost = "w" };
        cfg.Hosts["w"] = new HostConfig { Host = "10.0.0.1", Platform = "freebsd" };

        await Assert.That(() => cfg.ResolveHost(null)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task State_Dir_Defaults_By_Platform()
    {
        var cfg = new JobsConfig { RemoteStateDir = "/var/tmp/sshjobs" };

        await Assert.That(cfg.ResolveStateDir(new HostConfig())).IsEqualTo("/var/tmp/sshjobs");
        await Assert.That(cfg.ResolveStateDir(new HostConfig { Platform = "windows" }))
            .IsEqualTo(JobsConfig.DefaultWindowsStateDir);
    }

    [Test]
    public async Task State_Dir_Override_Wins()
    {
        var cfg = new JobsConfig();
        var host = new HostConfig { Platform = "windows", StateDir = @"D:\jobs" };

        await Assert.That(cfg.ResolveStateDir(host)).IsEqualTo(@"D:\jobs");
    }

    [Test]
    public async Task Exec_On_Windows_Rejects_Sudo_Before_Network()
    {
        var cfg = new JobsConfig { DefaultHost = "w" };
        cfg.Hosts["w"] = new HostConfig { Host = "10.0.0.1", Platform = "windows" };

        await Assert.That(() => ExecCommand.Run(cfg, "hostname", null, 5, sudo: true))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Job_Id_Must_Match_Generated_Format()
    {
        await Assert.That(JobPaths.IsSafeId("20261203-120000-abcdef")).IsTrue();
        await Assert.That(JobPaths.IsSafeId(".")).IsFalse();
        await Assert.That(JobPaths.IsSafeId("..")).IsFalse();
        await Assert.That(JobPaths.IsSafeId("../x")).IsFalse();
        await Assert.That(JobPaths.IsSafeId("20261203-120000-ABCDEF")).IsFalse();
        await Assert.That(JobPaths.IsSafeId("20261203-120000-abcde")).IsFalse();
    }
}
