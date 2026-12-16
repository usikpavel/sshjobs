using System.Text.Encodings.Web;
using System.Text.Json;

namespace SshJobs.Features.Jobs;

/// <summary>
/// Единый формат meta.json для Linux и Windows. Кириллица пишется как есть: имя и команду
/// читает дашборд, а Linux-скрипты вытаскивают name через sed.
/// </summary>
internal static class JobMeta
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
