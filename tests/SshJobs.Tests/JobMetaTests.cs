using System.Text.Json;
using SshJobs.Features.Jobs;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

/// <summary>
/// `meta.json` пишется без `\uXXXX`: имя и хвост команды вытаскиваются из файла через `sed`,
/// и экранированный текст иначе попадал в дашборд буквально (задача 034).
/// </summary>
public sealed class JobMetaTests
{
    [Test]
    public async Task MetaJson_Keeps_Cyrillic_As_Is()
    {
        var json = JsonSerializer.Serialize(new { name = "Инвентаризация Samba" }, JobStore.MetaJson);

        await Assert.That(json).Contains("Инвентаризация Samba");
        await Assert.That(json.Contains("\\u04")).IsFalse();
    }

    [Test]
    public async Task MetaJson_Keeps_Indented_Layout()
    {
        var json = JsonSerializer.Serialize(new { name = "Проверка" }, JobStore.MetaJson);

        await Assert.That(json).Contains("\n");
    }
}
