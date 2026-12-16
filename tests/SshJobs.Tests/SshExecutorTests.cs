using SshJobs.Features.Ssh;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

/// <summary>
/// Ключ кэша ssh-соединений. Два имени хоста в `hosts.json` могут указывать на одну машину под
/// разными пользователями — такие хосты не должны делить одно соединение (задача 034).
/// </summary>
public sealed class SshExecutorTests
{
    [Test]
    public async Task ConnectionKey_Differs_By_User()
    {
        var alice = new HostConfig { Host = "192.0.2.11", Port = 22, User = "alice" };
        var bob = new HostConfig { Host = "192.0.2.11", Port = 22, User = "bob" };

        await Assert.That(SshExecutor.ConnectionKey(alice))
            .IsNotEqualTo(SshExecutor.ConnectionKey(bob));
    }

    [Test]
    public async Task ConnectionKey_Same_For_Same_User_Host_Port()
    {
        var a = new HostConfig { Host = "192.0.2.11", Port = 22, User = "alice" };
        var b = new HostConfig { Host = "192.0.2.11", Port = 22, User = "alice" };

        await Assert.That(SshExecutor.ConnectionKey(a))
            .IsEqualTo(SshExecutor.ConnectionKey(b));
    }

    [Test]
    public async Task BuildRemote_Linux_Uses_Bash_And_Passes_Stdin()
    {
        var (remote, payload) = SshExecutor.BuildRemote(new HostConfig(), "hostname", "secret");

        await Assert.That(remote).Contains("bash -lc");
        await Assert.That(payload).IsEqualTo("secret");
    }

    [Test]
    public async Task BuildRemote_Windows_Uses_PowerShell_And_Base64_Payload()
    {
        var (remote, payload) = SshExecutor.BuildRemote(
            new HostConfig { Platform = "windows" }, "Write-Output 'привет'", null);

        await Assert.That(remote).Contains("powershell.exe");
        await Assert.That(remote).Contains("-EncodedCommand");
        await Assert.That(payload).IsNotNull();

        var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload ?? ""));
        await Assert.That(decoded).IsEqualTo("Write-Output 'привет'");
    }

    /// <summary>
    /// Задача 76.1: команда с двойными кавычками уходит на Windows в base64-payload,
    /// а не в командной строке; после декодирования текст обязан совпасть байт в байт.
    /// </summary>
    [Test]
    public async Task BuildRemote_Windows_Keeps_Double_Quotes()
    {
        const string command = "Import-Module WebAdministration; \"SITE=\" + (Get-Website -Name 'tests.usikpavel.ru').State";

        var (_, payload) = SshExecutor.BuildRemote(
            new HostConfig { Platform = "windows" }, command, null);

        var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload ?? ""));
        await Assert.That(decoded).IsEqualTo(command);
        await Assert.That(decoded).Contains("\"SITE=\"");
    }

    [Test]
    public async Task BuildRemote_Windows_Rejects_Stdin()
    {
        await Assert.That(() => SshExecutor.BuildRemote(
                new HostConfig { Platform = "windows" }, "hostname", "secret"))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task UsesFreshConnection_Windows_Only_When_Not_Reused()
    {
        var windows = new HostConfig { Platform = "windows" };

        await Assert.That(SshExecutor.UsesFreshConnection(windows, reuseConnection: false)).IsTrue();
        await Assert.That(SshExecutor.UsesFreshConnection(windows, reuseConnection: true)).IsFalse();
    }

    [Test]
    public async Task UsesFreshConnection_Linux_Always_Cached()
    {
        await Assert.That(SshExecutor.UsesFreshConnection(new HostConfig(), reuseConnection: false)).IsFalse();
    }
}
