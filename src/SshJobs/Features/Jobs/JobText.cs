using System.Text;

namespace SshJobs.Features.Jobs;

/// <summary>Разбор ответов удалённых скриптов — общий для Linux и Windows.</summary>
internal static class JobText
{
    /// <summary>Ответ grep, когда совпадений нет: один и тот же в скриптах Linux и Windows и в проверке ssh_wait.</summary>
    public const string NoMatches = "(no matches)";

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
