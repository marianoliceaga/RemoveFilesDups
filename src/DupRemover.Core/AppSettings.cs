using System.Text.Json;

namespace DupRemover.Core;

/// <summary>settings.json next to the exe: the chosen language and the desktop-shortcut question.</summary>
public sealed class AppSettings
{
    public const string FileName = "settings.json";

    /// <summary>"en" or "es"; null until the user picks one (then the app follows Windows' language).</summary>
    public string? Language { get; set; }

    /// <summary>True once the user said Yes to the desktop shortcut or ticked "Don't ask again".</summary>
    public bool ShortcutDontAsk { get; set; }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string PathIn(string? folder = null) => System.IO.Path.Combine(folder ?? AppFolder.Path, FileName);

    /// <summary>Defaults when the file is missing or unreadable.</summary>
    public static AppSettings Load(string? folder = null)
    {
        try
        {
            var path = PathIn(folder);
            if (!File.Exists(path)) return new AppSettings();
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json) ?? new AppSettings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new AppSettings(); }
    }

    /// <summary>False when the app's folder can't be written (the settings then only last for this run).</summary>
    public bool Save(string? folder = null)
    {
        try
        {
            File.WriteAllText(PathIn(folder), JsonSerializer.Serialize(this, Json));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
