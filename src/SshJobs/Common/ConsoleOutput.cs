using System.Text;

namespace SshJobs.Common;

/// <summary>
/// Вывод инструмента в UTF-8. Кодовую страницу консоли **не меняем**: она общая для всех процессов окна,
/// и после её смены у оболочки пропадает вывод. При перенаправлении (пайп, файл)
/// подменяем stdout/stderr на UTF-8-поток — тогда кириллица не рвёт захват вывода у вызывающей стороны;
/// в настоящую консоль .NET пишет Юникодом сам.
/// </summary>
public static class ConsoleOutput
{
    static bool _applied;

    /// <summary>Перевести stdout/stderr в UTF-8 при перенаправлении. Консоли может не быть — не падаем.</summary>
    public static void Utf8()
    {
        if (_applied) { return; }
        _applied = true;

        try
        {
            if (Console.IsOutputRedirected)
            {
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
            }

            if (Console.IsErrorRedirected)
            {
                Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
            }
        }
        catch (IOException)
        {
            // Консоли нет (служба) — печатаем как получится.
        }
        catch (System.Security.SecurityException)
        {
            // Нет прав — то же.
        }
    }
}
