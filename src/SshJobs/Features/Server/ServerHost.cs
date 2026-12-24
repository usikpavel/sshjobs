using SshJobs.Common.Logging;
using SshJobs.Features.Dashboard;
using SshJobs.Features.Diagnostics;
using SshJobs.Features.Jobs;
using SshJobs.Features.Lifecycle;
using SshJobs.Features.Mcp;
using SshJobs.Features.Nudge;
using SshJobs.Features.Ssh;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace SshJobs.Features.Server;

/// <summary>Сборка и запуск HTTP/MCP-сервера. Аргументы сюда уже разобраны фичей Cli.</summary>
public static class ServerHost
{
    /// <summary>
    /// Keep-alive для localhost-сервиса: фактически выключен, но конечным значением.
    /// <see cref="TimeSpan.MaxValue"/> в Kestrel .NET 10 переполняет таймер и закрывает
    /// idle-соединение через ~0.5 с — клиент получает fetch failed на повторном использовании
    /// сокета (проверено 24.12.2026: 467–540 ms вместо бесконечности).
    /// </summary>
    internal static readonly TimeSpan KeepAliveTimeout = TimeSpan.FromHours(24);

    public static async Task<int> RunAsync(ServerOptions options, CancellationToken ct)
    {
        var cfg = JobsConfig.Load(options.ConfigPath);

        var builder = WebApplication.CreateBuilder();

        // В консоли — только наши сообщения и предупреждения фреймворка. Формат с временем нужен,
        // чтобы по логу MCP-запросов было видно, что сервис жив и когда его вызывали.
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss ";
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var sshJobsLevel = LogLevel.Information;
        if (Enum.TryParse<LogLevel>(Environment.GetEnvironmentVariable("SSHJOBS_LOG_LEVEL"), ignoreCase: true, out var configuredLevel)
            && configuredLevel != LogLevel.None)
        {
            sshJobsLevel = configuredLevel;
        }

        builder.Logging.AddFilter("SshJobs", sshJobsLevel);
        if (sshJobsLevel <= LogLevel.Debug)
        {
            // Полный разбор соединений — только по явному запросу (SSHJOBS_LOG_LEVEL=Debug):
            // по умолчанию Kestrel-логи accept/close/FIN не пишем, они вытесняют MCP ->/<-.
            builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel.Connections", LogLevel.Debug);
            builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets", LogLevel.Debug);
        }

        // В фореграунде (задача VS Code) вывод иначе остаётся только в терминале задачи.
        // run.cmd задаёт SSHJOBS_LOG; без переменной (тесты, прямой запуск exe) файл не пишем.
        var logPath = Environment.GetEnvironmentVariable("SSHJOBS_LOG");
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            builder.Logging.AddProvider(new FileLoggerProvider(logPath));
        }

        // Клиент может считать штатное закрытие idle-соединения (KeepAliveTimeout, по умолчанию
        // 130 с) разрывом и не переподключаться. Сервис слушает только localhost и обслуживает
        // одного клиента — idle-таймаут и минимальные скорости обмена (240 Б/с) здесь не нужны.
        // Второе важно для ssh_wait: долгий ответ не должен обрываться «слишком медленной» передачей.
        builder.WebHost.ConfigureKestrel(o =>
        {
            // localhost MCP-клиента резолвится и в ::1, и в 127.0.0.1: слушаем оба loopback,
            // иначе клиент, выбравший IPv6, получает fetch failed при живом сервисе.
            // Middleware на каждом loopback пишет жизненный цикл соединения (Debug) и
            // подозрительные закрытия — без запроса, с обрывом или исключением (Warning).
            o.ListenLocalhost(options.Port, listen => listen.UseMcpConnectionLogging());
            o.Limits.KeepAliveTimeout = KeepAliveTimeout;
            o.Limits.MinRequestBodyDataRate = null;
            o.Limits.MinResponseDataRate = null;
        });

        builder.Services.AddSingleton(cfg);
        builder.Services.AddSingleton<SshExecutor>();
        builder.Services.AddSingleton<JobStore>();
        builder.Services.AddSingleton<ServerDiagnostics>();
        builder.Services.AddSingleton<McpConnectionTracker>();
        builder.Services.AddHostedService<JobJanitor>();

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<McpClientPresence>();
        builder.Services.AddHostedService<McpNudgeService>();

        if (options.ExitWithPid is > 0)
        {
            var pid = options.ExitWithPid.Value;
            builder.Services.AddHostedService(sp =>
                new ExitWithParent(
                    sp.GetRequiredService<IHostApplicationLifetime>(),
                    sp.GetRequiredService<ILogger<ExitWithParent>>(),
                    pid));
        }

        // Stateless: сервер не держит MCP-сессии. Состояние и так живёт в файлах на машине,
        // а перезапуск сервиса (пересборка, ручной старт) иначе рвёт клиента: он присылает
        // прежний Mcp-Session-Id и получает 400 «сессия неизвестна».
        builder.Services.AddMcpServer()
            .WithHttpTransport(o => o.Stateless = true)
            .WithTools<JobTools>();

        var app = builder.Build();

        var life = app.Services.GetRequiredService<IHostApplicationLifetime>();
        var lifecycleLog = app.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("SshJobs.Lifecycle");
        var diag = app.Services.GetRequiredService<ServerDiagnostics>();

        // Момент, когда порт действительно открыт. Раньше его приходилось восстанавливать по
        // startedAt из /health: клиент Comate опрашивает сервис через ~0.3 с после открытия окна
        // и, попав в закрытый порт, больше не переподключается (#039).
        life.ApplicationStarted.Register(() =>
        {
            var elapsed = Math.Max(0, (DateTimeOffset.UtcNow - diag.StartedAt).TotalSeconds);
            lifecycleLog.LogInformation(
                "sshjobs: listening on http://127.0.0.1:{Port}/mcp and http://[::1]:{Port}/mcp (ready {Elapsed:0.00} s after process start)",
                options.Port,
                options.Port,
                elapsed);
        });
        life.ApplicationStopping.Register(() =>
            lifecycleLog.LogWarning("sshjobs: stopping the service (pid {Pid})", Environment.ProcessId));
        life.ApplicationStopped.Register(() =>
            lifecycleLog.LogWarning("sshjobs: service stopped (pid {Pid})", Environment.ProcessId));

        // Отмечаем подключение клиента: self-nudge не трогает конфиг, если клиент уже пришёл.
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/mcp"))
            {
                ctx.RequestServices.GetRequiredService<McpClientPresence>().MarkSeen();
            }

            await next();
        });

        // Живой лог MCP-запросов: строка на входе и строка на выходе (метод, инструмент, статус, время).
        // Счётчик HTTP-запросов на соединении — до фильтра по /mcp: иначе /health и дашборд
        // выглядели бы как соединения «без запроса».
        app.UseMcpConnectionRequests();
        app.UseMcpRequestLogging();

        // Клиент MCP держит Mcp-Session-Id от прежнего запуска сервиса. В stateless-режиме сервер такой
        // заголовок отвергает (400 «not supported in stateless mode»), и после пересборки/перезапуска
        // соединение рвётся навсегда. Смысла заголовок не несёт — снимаем его до обработки запроса.
        app.Use(async (ctx, next) =>
        {
            ctx.Request.Headers.Remove("Mcp-Session-Id");
            await next();
        });

        app.MapGet("/health", (ServerDiagnostics diag) => Results.Ok(new
        {
            status = "ok",
            pid = diag.Pid,
            startedAt = diag.StartedAt,
            uptimeSeconds = diag.UptimeSeconds,
            version = diag.Version,
            defaultHost = cfg.DefaultHost,
            hosts = cfg.Hosts.Keys.ToArray(),
            exitWith = options.ExitWithPid,
            mcp = new
            {
                active = diag.ActiveRequests,
                total = diag.TotalRequests,
                lastStarted = diag.LastStarted,
                lastFinished = diag.LastFinished,
                lastAborted = diag.LastAborted,
            },
        }));

        app.MapMcp("/mcp");
        app.MapDashboard();

        app.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("SshJobs.Startup")
            .LogInformation(
                "sshjobs: starting the MCP server, port {Port} (default host: {Host}, config: {Config})",
                options.Port,
                cfg.DefaultHost,
                options.ConfigPath);

        lifecycleLog.LogInformation(
            "sshjobs: start pid {Pid}, version {Version}, startedAt {StartedAt:O}, exit-with {ExitWith}",
            diag.Pid,
            diag.Version,
            diag.StartedAt,
            options.ExitWithPid);

        try
        {
            await app.RunAsync(ct);
        }
        catch (Exception ex) when (PortConflict.IsAddressInUse(ex))
        {
            // Занятый порт разбираем внутри приложения: сообщение понятное, чужой процесс не трогаем,
            // код 0 — для задачи VS Code и повторного запуска это штатная ситуация.
            return await PortConflict.ReportAsync(options.Port, lifecycleLog, CancellationToken.None);
        }

        return 0;
    }
}
