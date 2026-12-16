using SshJobs.Features.Jobs;
using SshJobs.Features.Ssh;
using Microsoft.Extensions.FileProviders;

namespace SshJobs.Features.Dashboard;

/// <summary>
/// Веб-дашборд: та же служба отдаёт страницу со списком команд и живым хвостом лога.
/// Страница — статика в `wwwroot` (в пакете — рядом с sshjobs.dll): правишь файл и обновляешь вкладку,
/// пересборка не нужна. Слушает только 127.0.0.1 (см. ServerHost.cs), поэтому авторизация не нужна.
/// </summary>
public static class Dashboard
{
    public static void MapDashboard(this WebApplication app)
    {
        var webRoot = new PhysicalFileProvider(ResolveWebRoot(AppContext.BaseDirectory));
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = webRoot });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = webRoot });

        app.MapGet("/api/jobs", (JobStore jobs, string? host) =>
            Results.Json(jobs.List(host).Select(j => new
            {
                id = j.Id,
                state = j.State.ToString().ToLowerInvariant(),
                rc = j.ExitCode,
                pid = j.Pid,
                log = j.LogBytes,
                name = j.Name,
                startedUtc = j.StartedUtc,
                endedEpoch = j.EndedEpoch,
            })));

        app.MapGet("/api/jobs/{id}/tail", (JobStore jobs, string id, long offset, string? host) =>
        {
            var w = jobs.Tail(host, id, offset, 256 * 1024);
            return Results.Json(new { from = w.From, to = w.To, total = w.Total, nextOffset = w.To, reset = w.Reset, text = w.Text });
        });

        app.MapGet("/api/jobs/{id}/meta", (JobStore jobs, string id, string? host, string? lang) =>
        {
            var meta = jobs.Meta(host, id);
            return meta is null
                ? Results.NotFound(new { error = UiText.For(lang).MetaNotFound })
                : Results.Content(meta, "application/json; charset=utf-8");
        });

        app.MapGet("/api/config", (JobsConfig cfg) => Results.Json(new
        {
            project = cfg.DisplayProjectName,
            basePath = cfg.BaseDir,
            defaultHost = cfg.DefaultHost,
            stateDir = cfg.Hosts.TryGetValue(cfg.DefaultHost, out var defaultHost)
                ? cfg.ResolveStateDir(defaultHost)
                : cfg.RemoteStateDir,
            retentionHours = cfg.RetentionHours,
            cleanupIntervalMinutes = cfg.CleanupIntervalMinutes,
            maxOutputBytes = cfg.MaxOutputBytes,
        }));

        app.MapPost("/api/jobs/cleanup", (JobStore jobs, JobsConfig cfg, int? olderThanHours, string? host) =>
        {
            var hours = olderThanHours ?? cfg.RetentionHours;
            var r = jobs.Cleanup(host, hours);
            return Results.Json(new { removed = r.Removed, kept = r.Kept, failed = r.Failed, olderThanHours = hours });
        });

        // Удаление ТОЛЬКО выделенных команд (в дашборде строки помечаются кликом).
        app.MapPost("/api/jobs/delete", (JobStore jobs, DeleteJobsRequest body, string? host) =>
        {
            var r = jobs.Remove(host, body.Ids ?? []);
            return Results.Json(new { removed = r.Removed, kept = r.Kept });
        });
    }

    /// <summary>Каталог статики для сборки: исходный `wwwroot` рядом с проектом, иначе — рядом с exe.</summary>
    internal static string ResolveWebRoot(string baseDirectory)
        => ResolveWebRoot(baseDirectory, "SshJobs.csproj");

    /// <summary>
    /// Каталог статики: исходный `wwwroot` рядом с файлом проекта, а не его копия в `bin`.
    /// Копия обновляется только сборкой, поэтому правка страницы иначе не доезжает до браузера,
    /// пока сервис не остановят, не пересоберут и не запустят заново.
    /// </summary>
    internal static string ResolveWebRoot(string baseDirectory, string projectFileName)
    {
        for (var dir = new DirectoryInfo(baseDirectory); dir is not null; dir = dir.Parent)
        {
            var webRoot = Path.Combine(dir.FullName, "wwwroot");
            var project = Path.Combine(dir.FullName, projectFileName);
            if (File.Exists(project) && Directory.Exists(webRoot))
            {
                return webRoot;
            }
        }

        return Path.Combine(baseDirectory, "wwwroot");
    }
}

/// <summary>Тело запроса на удаление конкретных команд (дашборд: выделенные строки).</summary>
public sealed record DeleteJobsRequest(string[]? Ids);
