using System.Text;
using Microsoft.Extensions.Logging;
using SshJobs.Common.Logging;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

[NotInParallel]
public sealed class FileLoggerTests
{
    [Test]
    public async Task Writes_Message_And_Exception()
    {
        var path = TempPath();
        try
        {
            using var provider = new FileLoggerProvider(path);
            var logger = provider.CreateLogger("Test.Category");

            logger.LogInformation("hello {Name}", "world");
            logger.LogError(new InvalidOperationException("boom"), "failed");

            var text = File.ReadAllText(path);
            await Assert.That(text).Contains("info Test.Category: hello world");
            await Assert.That(text).Contains("fail Test.Category: failed");
            await Assert.That(text).Contains("InvalidOperationException: boom");
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Test]
    public async Task Rotates_Existing_File_To_Prev()
    {
        var path = TempPath();
        File.WriteAllText(path, "old", new UTF8Encoding(false));

        try
        {
            using var provider = new FileLoggerProvider(path);
            provider.CreateLogger("Test").LogWarning("new");

            await Assert.That(File.Exists(path + ".prev")).IsTrue();
            await Assert.That(File.ReadAllText(path + ".prev")).IsEqualTo("old");
            await Assert.That(File.ReadAllText(path)).Contains("warn Test: new");
        }
        finally
        {
            Cleanup(path);
            Cleanup(path + ".prev");
        }
    }

    private static string TempPath()
        => Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".log");

    private static void Cleanup(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
