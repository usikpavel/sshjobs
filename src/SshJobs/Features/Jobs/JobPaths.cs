namespace SshJobs.Features.Jobs;

/// <summary>
/// Общие правила для обоих backend'ов: идентификатор команды приходит извне (в т.ч. от модели),
/// поэтому он не должен выводить путь за каталог состояния.
/// </summary>
internal static class JobPaths
{
    /// <summary>Идентификатор команды: ровно `yyyyMMdd-HHmmss-xxxxxx` (xxxxxx — нижний hex).</summary>
    public static bool IsSafeId(string? id)
    {
        if (id is null || id.Length != 22 || id[8] != '-' || id[15] != '-')
        {
            return false;
        }

        for (var i = 0; i < 8; i++)
        {
            if (!char.IsAsciiDigit(id[i]))
            {
                return false;
            }
        }

        for (var i = 9; i < 15; i++)
        {
            if (!char.IsAsciiDigit(id[i]))
            {
                return false;
            }
        }

        for (var i = 16; i < 22; i++)
        {
            var c = id[i];
            if (!char.IsAsciiDigit(c) && (c < 'a' || c > 'f'))
            {
                return false;
            }
        }

        return true;
    }

    public static void EnsureSafeId(string id)
    {
        if (!IsSafeId(id))
        {
            throw new ArgumentException($"Некорректный идентификатор команды: '{id}'");
        }
    }
}
