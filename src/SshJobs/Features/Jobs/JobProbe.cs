namespace SshJobs.Features.Jobs;

/// <summary>
/// Проверка «жив ли процесс команды» на машине — одна bash-функция для всех скриптов реестра.
/// <para>
/// `kill -0` для этого не годится: команда может быть запущена через `sudo`, тогда её `run.sh`
/// принадлежит `root`, а статус запрашивает обычный пользователь. `kill -0` по чужому процессу
/// возвращает `EPERM` (проверено: `kill -0 1` из-под `pafnuty` → rc=1), и живая команда выглядела
/// «dead» (23.10.2026, обновление Immich). `/proc/&lt;pid&gt;` и `cmdline` читаются всем, поэтому
/// проверяем наличие каталога и сверяем командную строку с каталогом команды — заодно отсекаем
/// переиспользованный PID.
/// </para>
/// </summary>
internal static class JobProbe
{
    /// <summary>
    /// bash: `alive &lt;pid&gt; &lt;каталог команды&gt;` → 0, если процесс жив и это именно он.
    /// Переменные внутри локальные, чтобы не затирать `d`/`pid` вызывающего скрипта.
    ///
    /// Строка нормализуется в LF: файл в рабочей копии может быть с CRLF (`core.autocrlf=true`),
    /// а bash на удалённой машине не принимает `\r` в конце строки — падает на `alive() {\r`
    /// (23.10.2026, задача 042).
    /// </summary>
    internal static readonly string AliveFunction = """
        alive() {
          local p="$1" d="$2" c
          [ -d "/proc/$p" ] || return 1
          c=$(tr '\0' ' ' < "/proc/$p/cmdline" 2>/dev/null) || return 0
          [ -n "$c" ] || return 0
          case "$c" in *"$d"*) return 0 ;; esac
          return 1
        }
        """.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>Вызов проверки для текущей команды (`d` — её каталог, `pid` — из `pid`-файла).</summary>
    internal const string AliveCheck = "alive \"$pid\" \"$d\"";
}
