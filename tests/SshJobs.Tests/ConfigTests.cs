using SshJobs.Features.Ssh;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

/// <summary>
/// Одно правило путей: относительные пути в hosts.json считаются от каталога конфига,
/// имя проекта для дашборда — из конфига, иначе имя каталога конфига.
/// </summary>
public sealed class ConfigTests
{
    [Test]
    public async Task Paths_And_Project_Name_Are_Relative_To_Config_Directory()
    {
        var root = Path.Combine(Path.GetTempPath(), "sshjobs-config-" + Guid.NewGuid().ToString("N"));
        var configDir = Path.Combine(root, "Tools", "sshjobs");
        Directory.CreateDirectory(configDir);
        var configPath = Path.Combine(configDir, "hosts.json");
        File.WriteAllText(configPath, """{"defaultHost":"test","hosts":{}}""");
        try
        {
            var cfg = JobsConfig.Load(configPath);

            await Assert.That(cfg.BaseDir).IsEqualTo(Path.GetFullPath(configDir));
            await Assert.That(cfg.TrustFile).IsEqualTo("known_hosts");
            await Assert.That(cfg.DisplayProjectName).IsEqualTo("sshjobs");
            await Assert.That(cfg.ResolvePath("known_hosts"))
                .IsEqualTo(Path.Combine(Path.GetFullPath(configDir), "known_hosts"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Project_Name_From_Config_Wins()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sshjobs-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "hosts.json");
        File.WriteAllText(configPath, """{"projectName":"usikpavel.ru","defaultHost":"test","hosts":{}}""");
        try
        {
            var cfg = JobsConfig.Load(configPath);

            await Assert.That(cfg.DisplayProjectName).IsEqualTo("usikpavel.ru");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Absolute_Path_Is_Returned_As_Is()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sshjobs-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "hosts.json");
        File.WriteAllText(configPath, """{"defaultHost":"test","hosts":{}}""");
        var absolute = Path.GetFullPath(Path.Combine(dir, "elsewhere", "key"));
        try
        {
            var cfg = JobsConfig.Load(configPath);

            await Assert.That(cfg.ResolvePath(absolute)).IsEqualTo(absolute);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
