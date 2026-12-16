using System.Text.Json;

namespace SshJobs.Features.Ssh;

/// <summary>Описание одного хоста из hosts.json.</summary>
public sealed class HostConfig
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string User { get; set; } = "";

    /// <summary>Приватный ключ (путь из конфига; относительный — от каталога hosts.json).</summary>
    public string KeyFile { get; set; } = "";

    /// <summary>Команда, печатающая парольную фразу ключа в stdout (например, ssh keys\askpass.cmd).</summary>
    public string? AskpassCommand { get; set; }

    /// <summary>Либо файл с парольной фразой ключа (альтернатива AskpassCommand).</summary>
    public string? PassphraseFile { get; set; }

    /// <summary>Файл known_hosts для проверки ключа хоста.</summary>
    public string? KnownHostsFile { get; set; }

    /// <summary>Файл с паролем sudo (для команд с sudo).</summary>
    public string? SudoPasswordFile { get; set; }

    /// <summary>Платформа машины: linux (по умолчанию) или windows. Определяет backend команд.</summary>
    public string Platform { get; set; } = "linux";

    /// <summary>
    /// Каталог состояния команд на машине. null — значение по умолчанию: remoteStateDir (Linux)
    /// или C:\ProgramData\sshjobs (Windows).
    /// </summary>
    public string? StateDir { get; set; }

    public bool IsWindows => Platform.Equals("windows", StringComparison.OrdinalIgnoreCase);
}

public sealed class JobsConfig
{
    public string DefaultHost { get; set; } = "";

    /// <summary>Каталог состояния команд на машине (Linux; у Windows-хоста может быть переопределён).</summary>
    public string RemoteStateDir { get; set; } = "/var/tmp/sshjobs";

    /// <summary>Каталог состояния команд на Windows, если у хоста не задан stateDir.</summary>
    public const string DefaultWindowsStateDir = @"C:\ProgramData\sshjobs";

    /// <summary>Сколько байт вывода максимум отдавать в ответ инструмента.</summary>
    public int MaxOutputBytes { get; set; } = 32 * 1024;

    /// <summary>Сколько часов хранить завершённые команды (0 — не чистить автоматически).</summary>
    public int RetentionHours { get; set; } = 24;

    /// <summary>
    /// Предел размера лога команды, байт. При превышении лог обрезается, оставляя начало и конец
    /// (команда при этом не останавливается). 0 — не ограничивать.
    /// </summary>
    public long LogMaxBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>
    /// Схлопывать перезапись строки через '\r' прямо при записи лога: в файл попадает только то,
    /// что «осталось видимым» (как в терминале). Незавершённая строка перерисовывается на месте
    /// раз в 2 с, поэтому прогресс виден живьём. false — писать поток как есть.
    /// </summary>
    public bool LogCollapseCr { get; set; } = true;

    /// <summary>
    /// Таймаут старта команды (создание job), секунд: один для `ssh_exec` и `ssh_start`.
    /// Под нагрузкой WMI `Win32_Process.Create` и `powershell.exe` не укладывались в 30 с
    /// (задача 036); 90 с — запас в пределах клиентских 240 с.
    /// </summary>
    public int StartTimeoutSeconds { get; set; } = 90;

    /// <summary>Таймаут старта в миллисекундах — значение для `SshExecutor.Run`.</summary>
    public int StartTimeoutMs => Math.Max(1, StartTimeoutSeconds) * 1000;

    /// <summary>Как часто запускать автоочистку, минут.</summary>
    public int CleanupIntervalMinutes { get; set; } = 2;

    /// <summary>
    /// Наш trust-файл (как known_hosts), только его мы имеем право дописывать.
    /// По умолчанию — `known_hosts` рядом с hosts.json.
    /// </summary>
    public string TrustFile { get; set; } = "known_hosts";

    /// <summary>Политика для неизвестного ключа хоста: knownHosts (отказ) | tofu (запомнить) | insecure.</summary>
    public string HostKeyPolicy { get; set; } = "tofu";

    public Dictionary<string, HostConfig> Hosts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private string _baseDir = ".";

    public static JobsConfig Load(string path)
    {
        var json = File.ReadAllText(path);
        var cfg = JsonSerializer.Deserialize<JobsConfig>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) ?? throw new InvalidOperationException($"Could not read the config: {path}");
        cfg._baseDir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        return cfg;
    }

    /// <summary>Каталог конфига: от него считаются все относительные пути (одно правило).</summary>
    public string BaseDir => _baseDir;

    /// <summary>Имя проекта для заголовка дашборда; пусто — имя каталога конфига.</summary>
    public string ProjectName { get; set; } = "";

    public string DisplayProjectName
        => string.IsNullOrWhiteSpace(ProjectName) ? new DirectoryInfo(BaseDir).Name : ProjectName;

    /// <summary>Абсолютный путь — как есть; относительный — от каталога конфига.</summary>
    public string ResolvePath(string path)
    {
        if (Path.IsPathRooted(path))
        {
            return path;
        }

        return Path.GetFullPath(Path.Combine(BaseDir, path));
    }

    public HostConfig ResolveHost(string? host)
    {
        var key = string.IsNullOrWhiteSpace(host) ? DefaultHost : host!;
        if (!Hosts.TryGetValue(key, out var h))
        {
            throw new InvalidOperationException($"Unknown host '{key}'. In the config: {string.Join(", ", Hosts.Keys)}");
        }

        if (!h.Platform.Equals("linux", StringComparison.OrdinalIgnoreCase) && !h.IsWindows)
        {
            throw new InvalidOperationException(
                $"Host '{key}' has an unknown platform '{h.Platform}': expected linux or windows");
        }

        return h;
    }

    /// <summary>Каталог состояния команд хоста: своё значение или платформенное по умолчанию.</summary>
    public string ResolveStateDir(HostConfig h)
    {
        if (!string.IsNullOrWhiteSpace(h.StateDir))
        {
            return h.StateDir!;
        }

        return h.IsWindows ? DefaultWindowsStateDir : RemoteStateDir;
    }
}
