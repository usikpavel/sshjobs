using System.Text;

namespace SshJobs.Features.Jobs;

/// <summary>Разбор ответов удалённых скриптов — общий для Linux и Windows.</summary>
internal static class JobText
{
    /// <summary>Ответ grep, когда совпадений нет: один и тот же в скриптах Linux и Windows и в проверке ssh_wait.</summary>
    public const string NoMatches = "(no matches)";

    /// <summary>
    /// Есть ли в ответе grep настоящее совпадение. Пустой ответ — тоже «нет совпадений»:
    /// конвейер в старом скрипте Linux скрывал код grep и печатал пустоту (задача 76.2).
    /// </summary>
    public static bool IsMatch(string hits) => !string.IsNullOrWhiteSpace(hits) && !hits.Contains(NoMatches);

    public static (string Head, string Body) Split(string text, string marker)
    {
        var i = text.IndexOf(marker, StringComparison.Ordinal);
        return i < 0
            ? (text, string.Empty)
            : (text[..i], text[(i + marker.Length)..]);
    }

    public static Dictionary<string, string> ParseKeyValues(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = line.IndexOf('=');
            if (i > 0)
            {
                map[line[..i].Trim()] = line[(i + 1)..].Trim();
            }
        }

        return map;
    }

    public static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
}
