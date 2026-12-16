using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace SshJobs.Features.Ssh;

public sealed record ExecResult(int ExitCode, string StdOut, string StdErr, bool Truncated, long ElapsedMs)
{
    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append("exit=").Append(ExitCode).Append(", ").Append(ElapsedMs).Append(" ms");
        if (Truncated)
        {
            sb.Append(" (output truncated)");
        }

        if (StdOut.Length > 0)
        {
            sb.Append("\n--- stdout ---\n").Append(StdOut);
        }

        if (StdErr.Length > 0)
        {
            sb.Append("\n--- stderr ---\n").Append(StdErr);
        }

        return sb.ToString();
    }
}

/// <summary>
/// Исполнитель команд на машине. Держит одно долгоживущее ssh-соединение на хост
/// (у Windows-ssh мультиплексирования нет — проверено 12.10.2026).
/// Не sealed: тесты подменяют <see cref="Run"/> и проверяют обработку таймаутов без сети.
/// </summary>
public class SshExecutor(JobsConfig cfg, ILogger<SshExecutor>? log = null) : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, SshClient> _clients = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// powershell.exe -Command - не даёт выполнить скрипт с функциями и блоками целиком (он читает
    /// stdin построчно), а -EncodedCommand упирается в лимит командной строки Windows на длинных
    /// скриптах реестра. Поэтому скрипт передаётся в stdin в base64, а крошечный bootstrap читает
    /// его, декодирует и выполняет через Invoke-Expression — это целый скрипт, а не строки.
    /// </summary>
    private const string WindowsBootstrap = """
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $OutputEncoding = [Console]::OutputEncoding
        $ProgressPreference = 'SilentlyContinue'
        $global:LASTEXITCODE = 0
        $script = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([Console]::In.ReadToEnd().Trim()))
        try {
            & ([ScriptBlock]::Create($script))
            exit $LASTEXITCODE
        } catch {
            [Console]::Error.WriteLine($_)
            exit 1
        }
        """;

    internal static readonly string WindowsCommandLine =
        "powershell.exe -NoProfile -NonInteractive -OutputFormat Text -ExecutionPolicy Bypass -EncodedCommand " +
        Convert.ToBase64String(Encoding.Unicode.GetBytes(WindowsBootstrap));

    public JobsConfig Config { get; } = cfg;

    /// <param name="retryOnConnectionLoss">
    /// Повторить команду один раз после переподключения. Только для read-only запросов:
    /// при обрыве ответа команда могла уже выполниться, и повтор опасен для изменяющих операций.
    /// </param>
    /// <param name="reuseConnection">
    /// Использовать кэшированное соединение и для Windows. Только для read-only команд:
    /// WMI-процессы запущенных команд наследуют канал sshd, поэтому `Start` и изменяющие
    /// операции обязаны идти на свежем соединении (см. комментарий ниже).
    /// </param>
    public virtual ExecResult Run(
        string? host,
        string command,
        int timeoutMs = 120_000,
        string? stdin = null,
        int? maxBytes = null,
        bool retryOnConnectionLoss = false,
        bool reuseConnection = false)
    {
        var h = Config.ResolveHost(host);
        var (remoteCommand, payload) = BuildRemote(h, command, stdin);

        // Windows: WMI-процесс запускаемой команды наследует канал sshd и держит его, пока живёт.
        // На одном кэшированном соединении каналы копятся и упираются в MaxSessions — следующая
        // команда зависает. Поэтому Start и изменяющие операции идут на свежем соединении
        // (reuseConnection: false), а read-only — на кэшированном: их дети канал не держат.
        if (UsesFreshConnection(h, reuseConnection))
        {
            try
            {
                using var fresh = CreateClient(h);
                return Execute(fresh, remoteCommand, timeoutMs, payload, maxBytes);
            }
            catch (Exception ex) when (IsConnectionLoss(ex) && retryOnConnectionLoss)
            {
                using var retry = CreateClient(h);
                return Execute(retry, remoteCommand, timeoutMs, payload, maxBytes);
            }
        }

        var key = ConnectionKey(h);
        var client = ClientFor(h);

        try
        {
            return Execute(client, remoteCommand, timeoutMs, payload, maxBytes);
        }
        catch (Exception ex) when (IsConnectionLoss(ex))
        {
            Drop(key, client, h, ex);
            if (!retryOnConnectionLoss)
            {
                throw;
            }

            client = ClientFor(h);
            try
            {
                return Execute(client, remoteCommand, timeoutMs, payload, maxBytes);
            }
            catch (Exception retryEx) when (IsConnectionLoss(retryEx))
            {
                Drop(key, client, h, retryEx);
                throw;
            }
        }
    }

    /// <summary>Нужно ли новое соединение: Windows — да, кроме явно read-only вызовов.</summary>
    internal static bool UsesFreshConnection(HostConfig h, bool reuseConnection)
        => h.IsWindows && !reuseConnection;

    /// <summary>
    /// Собрать удалённую команду и stdin для неё. Linux — bash -lc и stdin как есть (sudo).
    /// Windows — PowerShell-bootstrap в командной строке, сама команда в stdin в base64:
    /// так снимаются кавычки, кириллица и лимит длины командной строки.
    /// </summary>
    internal static (string RemoteCommand, string? Payload) BuildRemote(HostConfig h, string command, string? stdin)
    {
        if (!h.IsWindows)
        {
            return ($"bash -lc {ShellQuote(command)}", stdin);
        }

        if (stdin is not null)
        {
            throw new InvalidOperationException("stdin is not supported for Windows commands (there is no sudo on Windows)");
        }

        return (WindowsCommandLine, Convert.ToBase64String(Encoding.UTF8.GetBytes(command)));
    }

    private ExecResult Execute(SshClient client, string remoteCommand, int timeoutMs, string? stdin, int? maxBytes)
    {
        var sw = Stopwatch.StartNew();
        using var cmd = client.CreateCommand(remoteCommand);
        cmd.CommandTimeout = TimeSpan.FromMilliseconds(timeoutMs);

        string stdout;
        if (stdin is null)
        {
            stdout = cmd.Execute();
        }
        else
        {
            // stdin нужен для sudo -S (пароль подаём в stdin, а не в командной строке).
            var task = cmd.ExecuteAsync(CancellationToken.None);
            using (var input = cmd.CreateInputStream())
            {
                var bytes = Encoding.UTF8.GetBytes(stdin);
                input.Write(bytes, 0, bytes.Length);
            }

            task.GetAwaiter().GetResult();
            stdout = cmd.Result ?? string.Empty;
        }

        sw.Stop();

        var outText = Cap(stdout, maxBytes, out var t1);
        var errText = Cap(cmd.Error ?? string.Empty, maxBytes, out var t2);
        return new ExecResult(cmd.ExitStatus ?? -1, outText, errText, t1 || t2, sw.ElapsedMilliseconds);
    }

    /// <summary>Пароль sudo (для команд с sudo). В командную строку не попадает — идёт в stdin.</summary>
    public string ReadSudoPassword(string? host)
    {
        var h = Config.ResolveHost(host);
        if (string.IsNullOrWhiteSpace(h.SudoPasswordFile))
        {
            throw new InvalidOperationException($"Host '{h.Host}' has no sudoPasswordFile configured");
        }

        return File.ReadAllText(Config.ResolvePath(h.SudoPasswordFile)).Trim();
    }

    private SshClient ClientFor(HostConfig h)
    {
        var cacheKey = ConnectionKey(h);
        lock (_gate)
        {
            if (_clients.TryGetValue(cacheKey, out var existing) && existing.IsConnected)
            {
                return existing;
            }

            existing?.Dispose();

            var client = CreateClient(h);
            _clients[cacheKey] = client;
            return client;
        }
    }

    /// <summary>Новое SSH-соединение: Windows-команды получают его, если не переиспользуют кэш (см. Run).</summary>
    private SshClient CreateClient(HostConfig h)
    {
        var passphrase = ReadPassphrase(h);
        var key = new PrivateKeyFile(Config.ResolvePath(h.KeyFile), passphrase);
        var connection = new Renci.SshNet.ConnectionInfo(
            h.Host, h.Port, h.User,
            new PrivateKeyAuthenticationMethod(h.User, key))
        {
            Timeout = TimeSpan.FromSeconds(15),
        };

        // Keep-alive нужен после сна/гибернации: TCP-соединение к машине остаётся
        // полумёртвым, а SshClient.IsConnected ещё какое-то время возвращает true.
        // Без keep-alive первый же вызов после пробуждения ждёт CommandTimeout.
        var client = new SshClient(connection)
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15),
        };
        client.HostKeyReceived += (_, e) => e.CanTrust = IsHostKeyTrusted(h, e);
        client.Connect();
        return client;
    }

    /// <summary>
    /// Убрать соединение из кэша после обрыва. Dispose отложен: этот же клиент мог ещё
    /// использоваться параллельным запросом, и мгновенное закрытие превратило бы его ошибку
    /// в ObjectDisposedException.
    /// </summary>
    private void Drop(string key, SshClient expected, HostConfig h, Exception error)
    {
        SshClient? dead = null;
        lock (_gate)
        {
            if (_clients.TryGetValue(key, out var current) && ReferenceEquals(current, expected))
            {
                _clients.Remove(key);
                dead = current;
            }
        }

        if (dead is null)
        {
            return;
        }

        log?.LogWarning(
            "ssh: connection to {Host} lost ({Error}); the cache is reset, the next call will reconnect",
            h.Host,
            error.Message);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                dead.Dispose();
            }
            catch
            {
                // Фоновая уборка не должна ронять сервис.
            }
        });
    }

    /// <summary>
    /// Ошибки, после которых соединение считается непригодным. SshOperationTimeoutException
    /// сюда тоже входит: на полумёртвом после сна сокете команда не отвечает до таймаута,
    /// и этот же клиент нельзя переиспользовать.
    /// </summary>
    private static bool IsConnectionLoss(Exception ex) =>
        ex is SshConnectionException
            or SshOperationTimeoutException
            or IOException
            or SocketException
            or ObjectDisposedException;

    /// <summary>
    /// Ключ кэша ssh-соединений — `user@host:port`, а не адрес. Два имени хоста в `hosts.json`
    /// могут указывать на одну машину под разными пользователями (`pafnuty` и `winborg`); общий
    /// кэш по адресу выполнил бы команду «winborg» под уже открытым соединением `pafnuty`
    /// (грабля 20.10.2026 — задача 034).
    /// </summary>
    internal static string ConnectionKey(HostConfig h) => $"{h.User}@{h.Host}:{h.Port}";

    /// <summary>
    /// Проверка ключа хоста. Ищем запись в нашем trust-файле и в known_hosts проекта (только чтение).
    /// Совпало — доверяем. Запись для хоста есть, но ключ другой — ОТКАЗ (возможная подмена).
    /// Записей нет — по политике: tofu (запомнить в trust-файле) / knownHosts (отказ) / insecure.
    /// </summary>
    private bool IsHostKeyTrusted(HostConfig h, HostKeyEventArgs e)
    {
        var presented = Convert.ToBase64String(e.HostKey);
        var candidates = new[] { h.Host, $"[{h.Host}]:{h.Port}" };

        var trustPath = Config.ResolvePath(Config.TrustFile);
        var files = new List<string>();
        if (!string.IsNullOrWhiteSpace(h.KnownHostsFile))
        {
            files.Add(Config.ResolvePath(h.KnownHostsFile));
        }

        files.Add(trustPath);

        var sawEntryForHost = false;
        foreach (var file in files)
        {
            if (!File.Exists(file))
            {
                continue;
            }

            foreach (var (hosts, keyType, key) in ReadKnownHosts(file))
            {
                if (!candidates.Any(c => hosts.Contains(c, StringComparer.OrdinalIgnoreCase)))
                {
                    continue;
                }

                sawEntryForHost = true;
                if (keyType == e.HostKeyName && key == presented)
                {
                    return true;
                }
            }
        }

        var fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=');

        if (sawEntryForHost)
        {
            e.CanTrust = false;
            throw new SshConnectionException(
                $"Host key {h.Host} does NOT match the stored one ({e.HostKeyName} {fingerprint}). " +
                "The host may have been substituted — the connection was rejected.");
        }

        if (Config.HostKeyPolicy.Equals("insecure", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Config.HostKeyPolicy.Equals("tofu", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(trustPath)!);
            File.AppendAllText(trustPath, $"{h.Host} {e.HostKeyName} {presented}{Environment.NewLine}");
            Console.Error.WriteLine(
                $"sshjobs: first contact with {h.Host} — remembered the {e.HostKeyName} {fingerprint} key in {trustPath}");
            return true;
        }

        return false;
    }

    private static IEnumerable<(string[] Hosts, string KeyType, string Key)> ReadKnownHosts(string path)
    {
        foreach (var line in File.ReadLines(path))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
            {
                continue;
            }

            yield return (parts[0].Split(','), parts[1], parts[2]);
        }
    }

    private string ReadPassphrase(HostConfig h)
    {
        if (!string.IsNullOrWhiteSpace(h.PassphraseFile))
        {
            return File.ReadAllText(Config.ResolvePath(h.PassphraseFile)).Trim();
        }

        if (string.IsNullOrWhiteSpace(h.AskpassCommand))
        {
            return string.Empty;
        }

        var path = Config.ResolvePath(h.AskpassCommand);
        // askpass — обычный .cmd вида `@echo <парольная фраза>`.
        // Кавычки удваиваем: путь может содержать пробелы ("xubuntu E480").
        var psi = new ProcessStartInfo("cmd.exe", $"/d /c \"\"{path}\"\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start askpass: {path}");
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10_000);

        var passphrase = text.Trim();
        if (passphrase.Length == 0)
        {
            throw new InvalidOperationException($"askpass did not return a passphrase: {path}");
        }

        return passphrase;
    }

    private string Cap(string text, int? maxBytes, out bool truncated)
    {
        var max = maxBytes ?? Config.MaxOutputBytes;
        if (max > 0 && text.Length > max)
        {
            truncated = true;
            return text[..max] + $"\n… (truncated, {text.Length} characters in total)";
        }

        truncated = false;
        return text;
    }

    internal static string ShellQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var c in _clients.Values)
            {
                c.Dispose();
            }

            _clients.Clear();
        }
    }
}
