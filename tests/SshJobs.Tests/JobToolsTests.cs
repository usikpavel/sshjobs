using System.Diagnostics;
using SshJobs.Features.Jobs;
using SshJobs.Features.Mcp;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

/// <summary>
/// Ожидание в MCP-инструментах не должно переживать отмену запроса клиентом: иначе сервер
/// продолжает опрашивать команду и отвечает в уже закрытое соединение (задача 017).
/// Клиент Comate по умолчанию ждёт ответ 30 с, поэтому у сервера есть потолок 180 с.
/// </summary>
public sealed class JobToolsTests
{
    [Test]
    public async Task EffectiveTimeout_Uses_Default_And_Caps_At_180()
    {
        await Assert.That(JobTools.EffectiveTimeout(0, 120)).IsEqualTo(120);
        await Assert.That(JobTools.EffectiveTimeout(-1, 60)).IsEqualTo(60);
        await Assert.That(JobTools.EffectiveTimeout(30, 120)).IsEqualTo(30);
        await Assert.That(JobTools.EffectiveTimeout(600, 120)).IsEqualTo(180);
    }

    [Test]
    public async Task WaitFor_Stops_On_Cancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));
        var sw = Stopwatch.StartNew();

        await Assert.That(() =>
        {
            JobTools.WaitFor(
                () => false,
                TimeSpan.FromSeconds(30),
                TimeSpan.FromMilliseconds(50),
                cts.Token);
            return 0;
        }).Throws<OperationCanceledException>();

        await Assert.That(sw.ElapsedMilliseconds).IsLessThan(3000);
    }

    [Test]
    public async Task WaitFor_Returns_When_Done()
    {
        var calls = 0;

        JobTools.WaitFor(
            () => ++calls >= 3,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(10),
            CancellationToken.None);

        await Assert.That(calls).IsGreaterThanOrEqualTo(3);
    }

    [Test]
    public async Task WaitFor_Returns_On_Timeout()
    {
        var sw = Stopwatch.StartNew();

        JobTools.WaitFor(
            () => false,
            TimeSpan.FromMilliseconds(150),
            TimeSpan.FromMilliseconds(20),
            CancellationToken.None);

        await Assert.That(sw.ElapsedMilliseconds).IsGreaterThanOrEqualTo(100);
        await Assert.That(sw.ElapsedMilliseconds).IsLessThan(3000);
    }

    [Test]
    public async Task IsMatch_Treats_Empty_And_Sentinel_As_No_Match()
    {
        await Assert.That(JobText.IsMatch(string.Empty)).IsFalse();
        await Assert.That(JobText.IsMatch("  \n")).IsFalse();
        await Assert.That(JobText.IsMatch(JobText.NoMatches)).IsFalse();
        await Assert.That(JobText.IsMatch("2026-12-16 10:00:00 ERROR boom")).IsTrue();
    }
}
