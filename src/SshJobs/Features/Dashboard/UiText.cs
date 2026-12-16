namespace SshJobs.Features.Dashboard;

/// <summary>
/// Тексты дашборда, которые готовит сервер (ошибки API). Язык выбирает страница полем `lang`;
/// пустое или неизвестное значение — английский.
/// </summary>
public sealed class UiText
{
    public static readonly UiText English = new()
    {
        MetaNotFound = "meta.json was not found",
    };

    public static readonly UiText Russian = new()
    {
        MetaNotFound = "meta.json не найден",
    };

    public required string MetaNotFound { get; init; }

    /// <summary>Тексты для языка страницы: `ru` — русский, всё остальное — английский.</summary>
    public static UiText For(string? language)
        => string.Equals(language, "ru", StringComparison.OrdinalIgnoreCase) ? Russian : English;
}
