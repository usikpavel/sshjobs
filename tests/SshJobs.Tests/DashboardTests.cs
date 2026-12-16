using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

/// <summary>
/// Дашборд читает dashboard.html с диска, поэтому проверяем исходник: завершённая строка
/// Windows-лога приходит как "текст\r\n", и segment() не должен принять хвостовой '\r'
/// за перерисовку прогресса — иначе в UI пустая строка вместо вывода (найдено на реальном Windows-хосте).
/// </summary>
public sealed class DashboardTests
{
    [Test]
    public async Task CompleteLine_Strips_Trailing_Cr_Before_Redraw_Logic()
    {
        var html = File.ReadAllText(DashboardPath());

        await Assert.That(html).Contains("function completeLine");
        await Assert.That(html).Contains("const line = completeLine(pending.slice(0, i));");
        await Assert.That(html.Contains("const line = segment(pending.slice(0, i));")).IsFalse();
    }

    [Test]
    public async Task Tail_Skips_Finished_Job_With_Complete_Cursor()
    {
        var html = File.ReadAllText(DashboardPath());

        await Assert.That(html).Contains("j.state !== 'running' && cursor === (j.log || 0)");
    }

    [Test]
    public async Task Dashboard_Shows_Project_Name_In_Title_And_Header()
    {
        var html = File.ReadAllText(DashboardPath());

        await Assert.That(html).Contains("id=\"brand\"");
        await Assert.That(html).Contains("document.title = cfg.project + ' — sshjobs'");
        await Assert.That(html).Contains("$('brand').textContent = cfg.project + ' — sshjobs'");
        await Assert.That(html).Contains("$('brand').title = cfg.basePath");
    }

    [Test]
    public async Task Config_Endpoint_Returns_Project_Identity()
    {
        var source = File.ReadAllText(DashboardSourcePath());

        await Assert.That(source).Contains("project = cfg.DisplayProjectName");
        await Assert.That(source).Contains("basePath = cfg.BaseDir");
    }

    private static string DashboardPath()
        => Path.Combine(RepoRoot(), "src", "SshJobs", "wwwroot", "index.html");

    private static string DashboardSourcePath() => DashboardFile("Dashboard.cs");

    private static string DashboardFile(string fileName)
        => Path.Combine(RepoRoot(), "src", "SshJobs", "Features", "Dashboard", fileName);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "sshjobs.slnx")))
        {
            dir = dir.Parent;
        }

        if (dir is null)
        {
            throw new InvalidOperationException("не найден корень репозитория (sshjobs.slnx)");
        }

        return dir.FullName;
    }
}
