using System.Globalization;

namespace DupRemover.Core;

public enum AppLanguage { English, Spanish }

/// <summary>
/// The current UI language, its formatting culture, and the translated texts (see <see cref="Strings"/>).
/// Changing the language raises <see cref="LanguageChanged"/> so the UI can re-apply its texts live.
/// </summary>
public static class Loc
{
    private static readonly CultureInfo English = MakeEnglish();
    private static readonly CultureInfo Spanish = MakeSpanish();

    public static AppLanguage Language { get; private set; } = AppLanguage.English;

    /// <summary>Numbers and dates follow the language: 1,234.5 and M/d/yyyy (English); 1.234,5 and dd/MM/yyyy (Spanish).</summary>
    public static CultureInfo Culture => Language == AppLanguage.Spanish ? Spanish : English;

    public static event EventHandler? LanguageChanged;

    public static void SetLanguage(AppLanguage language)
    {
        Language = language;
        CultureInfo.DefaultThreadCurrentCulture = Culture;
        CultureInfo.DefaultThreadCurrentUICulture = Culture;
        CultureInfo.CurrentCulture = Culture;
        CultureInfo.CurrentUICulture = Culture;
        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>"en" / "es" (as stored in the settings file).</summary>
    public static string Code(AppLanguage l) => l == AppLanguage.Spanish ? "es" : "en";

    public static AppLanguage? FromCode(string? code) => code?.Trim().ToLowerInvariant() switch
    {
        "en" => AppLanguage.English,
        "es" => AppLanguage.Spanish,
        _ => null,
    };

    /// <summary>First launch: Spanish when Windows' display language is Spanish, otherwise English.</summary>
    public static AppLanguage FromWindows() =>
        CultureInfo.InstalledUICulture.TwoLetterISOLanguageName == "es" || CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es"
            ? AppLanguage.Spanish : AppLanguage.English;

    /// <summary>The text for <paramref name="key"/> in the current language (the key itself in brackets if it's missing).</summary>
    public static string T(string key)
    {
        if (!Strings.Table.TryGetValue(key, out var t)) return $"[{key}]";
        return Language == AppLanguage.Spanish ? t.Es : t.En;
    }

    /// <summary>Formats the text for <paramref name="key"/> with the current culture.</summary>
    public static string F(string key, params object?[] args) => string.Format(Culture, T(key), args);

    /// <summary>A text that is translated when it's shown, so it follows later language changes.</summary>
    public static LocText Text(string key, params object?[] args) => new(key, args);

    private static CultureInfo MakeEnglish()
    {
        var c = (CultureInfo)CultureInfo.GetCultureInfo("en-US").Clone();
        c.NumberFormat.NumberDecimalSeparator = ".";
        c.NumberFormat.NumberGroupSeparator = ",";
        c.DateTimeFormat.ShortDatePattern = "M/d/yyyy";
        return c;
    }

    private static CultureInfo MakeSpanish()
    {
        CultureInfo baseCulture;
        try { baseCulture = CultureInfo.GetCultureInfo("es-419"); }
        catch (CultureNotFoundException) { baseCulture = CultureInfo.GetCultureInfo("es-ES"); }
        var c = (CultureInfo)baseCulture.Clone();
        c.NumberFormat.NumberDecimalSeparator = ",";
        c.NumberFormat.NumberGroupSeparator = ".";
        c.NumberFormat.NumberGroupSizes = [3];
        c.DateTimeFormat.ShortDatePattern = "dd/MM/yyyy";
        c.DateTimeFormat.ShortTimePattern = "HH:mm";
        c.DateTimeFormat.LongTimePattern = "HH:mm:ss";
        return c;
    }
}

/// <summary>
/// A translatable text: a key plus arguments, turned into words only when shown (<see cref="ToString"/>),
/// so reasons kept in results (skipped files, merge plans) follow a later language change.
/// </summary>
public sealed class LocText
{
    private readonly string? _key;
    private readonly object?[] _args;
    private readonly string? _raw;

    public LocText(string key, params object?[] args) { _key = key; _args = args; }
    private LocText(string raw) { _raw = raw; _args = []; }

    /// <summary>Text that is shown as is (e.g. an error message from Windows).</summary>
    public static LocText Raw(string text) => new(text);

    public override string ToString() => _key == null ? _raw ?? "" : Loc.F(_key, _args);
}
