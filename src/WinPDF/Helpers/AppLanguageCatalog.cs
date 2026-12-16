namespace WinPDF.Helpers;

/// <summary>
/// Describes a UI display language supported by WinPDF.
/// </summary>
/// <param name="Code">BCP-47 language tag (e.g. <c>en-US</c>, <c>pt-BR</c>, <c>es-ES</c>, <c>fr-FR</c>).</param>
/// <param name="NativeName">Display name written in the language itself.</param>
/// <param name="IsBeta">Whether this translation is experimental (AI-translated / awaiting community review).</param>
public sealed record AppLanguageInfo(string Code, string NativeName, bool IsBeta);

/// <summary>
/// Central catalog of UI languages and their readiness status (Ready vs. Beta).
/// </summary>
public static class AppLanguageCatalog
{
    /// <summary>
    /// Gets all languages bundled with WinPDF, ordered alphabetically by native display name.
    /// </summary>
    public static IReadOnlyList<AppLanguageInfo> All { get; } =
    [
        new("de-DE", "Deutsch", IsBeta: true),
        new("en-US", "English", IsBeta: false),
        new("es-ES", "Español (España)", IsBeta: true),
        new("es-419", "Español (Latinoamérica)", IsBeta: true),
        new("fr-FR", "Français", IsBeta: true),
        new("it-IT", "Italiano", IsBeta: true),
        new("nl-NL", "Nederlands", IsBeta: true),
        new("pl-PL", "Polski", IsBeta: true),
        new("pt-BR", "Português (Brasil)", IsBeta: false),
        new("tr-TR", "Türkçe", IsBeta: true),
        new("ru-RU", "Русский", IsBeta: true),
        new("uk-UA", "Українська", IsBeta: true),
        new("zh-CN", "中文 (简体)", IsBeta: true),
        new("zh-TW", "中文 (繁體)", IsBeta: true),
        new("ja-JP", "日本語", IsBeta: true),
        new("ko-KR", "한국어", IsBeta: true)
    ];

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="languageCode"/> is marked as a Beta translation.
    /// </summary>
    /// <param name="languageCode">BCP-47 language tag.</param>
    public static bool IsBeta(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            return false;
        }

        for (int i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Code, languageCode, StringComparison.OrdinalIgnoreCase))
            {
                return All[i].IsBeta;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="languageCode"/> is available under the current
    /// <paramref name="includeBeta"/> setting.
    /// </summary>
    /// <param name="languageCode">BCP-47 language tag.</param>
    /// <param name="includeBeta">Whether Beta languages are enabled.</param>
    public static bool IsSupported(string? languageCode, bool includeBeta)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            return false;
        }

        for (int i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Code, languageCode, StringComparison.OrdinalIgnoreCase))
            {
                return includeBeta || !All[i].IsBeta;
            }
        }

        return false;
    }
}
