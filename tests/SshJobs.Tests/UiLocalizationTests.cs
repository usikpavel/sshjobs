using System.Text.Json;
using System.Text.RegularExpressions;
using SshJobs.Features.Dashboard;
using SshJobs.Features.Jobs;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

/// <summary>
/// Локализация дашборда: английский по умолчанию, русский — переключателем, как в issues-mcp.
/// Словари — `wwwroot/i18n`, статические тексты — через data-i18n, серверные — через UiText.
/// </summary>
public sealed class UiLocalizationTests
{
    [Test]
    public async Task UiText_Defaults_To_English()
        => await Assert.That(UiText.For(null).MetaNotFound).IsEqualTo("meta.json was not found");

    [Test]
    public async Task UiText_Returns_Russian_For_Ru()
        => await Assert.That(UiText.For("RU").MetaNotFound).IsEqualTo("meta.json не найден");

    [Test]
    public async Task Dictionaries_Have_Same_Keys_And_Placeholders()
    {
        var (en, ru) = ReadDictionaries();

        await Assert.That(string.Join(",", en.Keys.OrderBy(key => key, StringComparer.Ordinal)))
            .IsEqualTo(string.Join(",", ru.Keys.OrderBy(key => key, StringComparer.Ordinal)));

        foreach (var (key, value) in en)
        {
            await Assert.That(value.Length > 0).IsTrue();
            await Assert.That(ru[key].Length > 0).IsTrue();
            await Assert.That(string.Join(",", Placeholders(value)))
                .IsEqualTo(string.Join(",", Placeholders(ru[key])));
        }
    }

    [Test]
    public async Task Every_Data_Attribute_Key_Exists_In_Dictionaries()
    {
        var (en, ru) = ReadDictionaries();
        var html = File.ReadAllText(Path.Combine(WebRoot(), "index.html"));
        var keys = Regex.Matches(html, "data-i18n(?:-title|-aria-label|-placeholder)?=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        await Assert.That(keys.Count).IsGreaterThan(0);
        foreach (var key in keys)
        {
            await Assert.That(en.ContainsKey(key)).IsTrue();
            await Assert.That(ru.ContainsKey(key)).IsTrue();
        }
    }

    [Test]
    public async Task Every_Translation_Key_Is_Used()
    {
        var (en, _) = ReadDictionaries();
        var sources = File.ReadAllText(Path.Combine(WebRoot(), "index.html"))
            + File.ReadAllText(Path.Combine(WebRoot(), "i18n.js"));

        foreach (var key in en.Keys)
        {
            if (key.StartsWith("state.", StringComparison.Ordinal))
            {
                continue; // ключ собирается из кода: `'state.' + state`
            }

            var used = sources.Contains('"' + key + '"', StringComparison.Ordinal)
                || sources.Contains('\'' + key + '\'', StringComparison.Ordinal);
            await Assert.That(used).IsTrue();
        }
    }

    [Test]
    public async Task State_Labels_Are_Translated()
    {
        var (en, ru) = ReadDictionaries();

        foreach (var state in new[] { "running", "done", "dead", "missing" })
        {
            await Assert.That(en.ContainsKey("state." + state)).IsTrue();
            await Assert.That(ru.ContainsKey("state." + state)).IsTrue();
        }
    }

    [Test]
    public async Task Default_Language_Is_English()
    {
        var scripts = File.ReadAllText(Path.Combine(WebRoot(), "i18n.js"));

        await Assert.That(scripts.Contains("const DEFAULT_LANG = 'en';")).IsTrue();
        await Assert.That(scripts.Contains("navigator.language")).IsFalse();
    }

    [Test]
    public async Task Language_Change_Notifies_The_Page()
    {
        var scripts = File.ReadAllText(Path.Combine(WebRoot(), "i18n.js"));
        var page = File.ReadAllText(Path.Combine(WebRoot(), "index.html"));

        await Assert.That(scripts.Contains("document.dispatchEvent(new CustomEvent('i18n:changed'))")).IsTrue();
        await Assert.That(page.Contains("document.addEventListener('i18n:changed'")).IsTrue();
    }

    [Test]
    public async Task Grep_NoMatches_Marker_Matches_The_Shared_Constant()
    {
        var linux = LinuxJobsBackend.BuildGrepScript("/tmp/job", "x", 5, 0, false);
        var windows = WindowsJobsBackend.BuildGrepScript(@"C:\job", "x", 5, 0, false);

        await Assert.That(linux.Contains(JobText.NoMatches)).IsTrue();
        await Assert.That(windows.Contains(JobText.NoMatches)).IsTrue();
    }

    static (Dictionary<string, string> En, Dictionary<string, string> Ru) ReadDictionaries()
    {
        var root = Path.Combine(WebRoot(), "i18n");
        return (Read(Path.Combine(root, "en.json")), Read(Path.Combine(root, "ru.json")));
    }

    static Dictionary<string, string> Read(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.EnumerateObject()
            .ToDictionary(
                property => property.Name,
                property => property.Value.GetString() ?? string.Empty,
                StringComparer.Ordinal);
    }

    static IReadOnlyList<string> Placeholders(string value)
        => Regex.Matches(value, "\\{(\\w+)\\}")
            .Select(match => match.Groups[1].Value)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

    static string WebRoot() => Path.Combine(RepoRoot(), "src", "SshJobs", "wwwroot");

    static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "sshjobs.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repository root not found (sshjobs.slnx)");
    }
}
