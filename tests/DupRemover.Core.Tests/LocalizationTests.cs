using System.Text.RegularExpressions;

namespace DupRemover.Core.Tests;

/// <summary>Tests that switch the global language run alone (not in parallel with the English-text tests).</summary>
[CollectionDefinition("Language", DisableParallelization = true)]
public sealed class LanguageCollection;

[Collection("Language")]
public sealed class LocalizationTests
{
    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "DupRemover.slnx"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }

    /// <summary>Every "Area.Name" key referenced from code or XAML (Loc.T/F/Text, local:Tr.*).</summary>
    private static HashSet<string> KeysUsedInSource()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var src = Path.Combine(RepoRoot(), "src");
        foreach (var file in Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
                     .Where(f => f.EndsWith(".cs") || f.EndsWith(".xaml"))
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                                 !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") &&
                                 !f.EndsWith("Strings.cs")))
        {
            var text = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(text, "\"([A-Z][A-Za-z]+\\.[A-Z][A-Za-z0-9]+)\""))
                keys.Add(m.Groups[1].Value);
        }
        return keys;
    }

    private static void WithLanguage(AppLanguage l, Action a)
    {
        Loc.SetLanguage(l);
        try { a(); }
        finally { Loc.SetLanguage(AppLanguage.English); }
    }

    [Fact]
    public void Every_key_used_in_the_app_has_both_translations()
    {
        var missing = KeysUsedInSource().Where(k => !Strings.Table.ContainsKey(k)).OrderBy(k => k).ToList();
        Assert.Empty(missing);
        foreach (var (key, (en, es)) in Strings.Table)
        {
            Assert.False(string.IsNullOrWhiteSpace(en), key + " has no English text");
            Assert.False(string.IsNullOrWhiteSpace(es), key + " has no Spanish text");
        }
    }

    [Fact]
    public void No_unused_translations()
    {
        var used = KeysUsedInSource();
        Assert.Empty(Strings.Table.Keys.Where(k => !used.Contains(k)).OrderBy(k => k));
    }

    [Fact]
    public void English_and_Spanish_use_the_same_placeholders()
    {
        static string Holes(string s) => string.Join(",", Regex.Matches(s, @"\{(\d+)").Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x));
        foreach (var (key, (en, es)) in Strings.Table)
            Assert.True(Holes(en) == Holes(es), $"{key}: '{Holes(en)}' vs '{Holes(es)}'");
    }

    [Fact]
    public void Every_text_formats_without_errors_in_both_languages()
    {
        var args = Enumerable.Range(0, 8).Select(i => (object)(i + 1)).ToArray();
        foreach (var lang in new[] { AppLanguage.English, AppLanguage.Spanish })
            WithLanguage(lang, () =>
            {
                foreach (var key in Strings.Table.Keys)
                {
                    var holes = Regex.Matches(Strings.Table[key].En, @"\{(\d+):HH").Count;
                    var a = holes > 0 ? [DateTime.Now, .. args] : args;
                    _ = Loc.F(key, a);
                }
            });
    }

    [Fact]
    public void Spanish_formats_numbers_and_dates_the_Spanish_way()
    {
        WithLanguage(AppLanguage.Spanish, () =>
        {
            Assert.Equal("1,5 KB", SizeFormat.Format(1536));
            Assert.Equal("1.000 B", SizeFormat.Format(1000));
            Assert.Equal("Análisis completado. 12.345 archivos comparados.", Loc.F("Scan.Completed", 12345));
            Assert.Equal("01/12/2026 15:04", new DateTime(2026, 12, 1, 15, 4, 0).ToString("g", Loc.Culture));
        });
        Assert.Equal("1.5 KB", SizeFormat.Format(1536));
        Assert.Equal("1,000 B", SizeFormat.Format(1000));
        Assert.Equal("Scan completed. 12,345 files compared.", Loc.F("Scan.Completed", 12345));
    }

    [Fact]
    public void Kept_reasons_follow_a_later_language_change()
    {
        var item = new SkippedItem(@"C:\x", Loc.Text("Skip.HardLinks", 3));
        Assert.Equal("Has 3 hard links", item.Reason);
        WithLanguage(AppLanguage.Spanish, () => Assert.Equal("Tiene 3 vínculos físicos", item.Reason));
        Assert.Equal("Has 3 hard links", item.Reason);
        Assert.Equal("as is", new SkippedItem("p", LocText.Raw("as is")).Reason);
    }

    [Fact]
    public void Missing_key_is_visible_instead_of_crashing()
    {
        Assert.Equal("[No.SuchKey]", Loc.T("No.SuchKey"));
    }

    [Fact]
    public void Language_codes_round_trip()
    {
        Assert.Equal(AppLanguage.Spanish, Loc.FromCode("es"));
        Assert.Equal(AppLanguage.English, Loc.FromCode(" EN "));
        Assert.Null(Loc.FromCode("fr"));
        Assert.Null(Loc.FromCode(null));
        Assert.Equal("es", Loc.Code(AppLanguage.Spanish));
    }

    private sealed class Remover : IFileRemover
    {
        public void Recycle(string path) => File.Delete(path);
        public void DeletePermanently(string path) => File.Delete(path);
    }

    private sealed class NoPolicy : IRecycleBinPolicy
    {
        public LocText? GetPermanentReason(string path, long size) => null;
    }

    [Fact]
    public void Merge_log_is_written_in_the_current_language()
    {
        using var t = new TempDir();
        var b = t.Dir("BASE");
        t.File(@"BASE\a.txt", "same");
        t.File(@"Other\a.txt", "same");
        t.File(@"Other\new.txt", "new");
        var log = Path.Combine(t.Root, "log.txt");
        WithLanguage(AppLanguage.Spanish, () =>
        {
            var m = new BaseMerger(new Remover(), new NoPolicy());
            var plan = m.Analyze(b, [Path.Combine(t.Root, "Other")], new HashSet<string>(), new DeletionProgress(), CancellationToken.None);
            m.Execute(plan, new HashSet<string>(), log, new DeletionProgress(), CancellationToken.None);
        });
        var text = File.ReadAllText(log);
        Assert.Contains("registro de combinación en BASE", text);
        Assert.Contains("MOVIDO A BASE", text);
        Assert.Contains("ELIMINADO (Papelera)", text);
        Assert.Contains("CARPETA ELIMINADA", text);
    }

    [Fact]
    public void Group_header_is_translated()
    {
        var g = new DuplicateGroup([new FileRecord(@"C:\a\x.mp3", 2048, DateTime.UtcNow, 0), new FileRecord(@"C:\b\x.mp3", 2048, DateTime.UtcNow, 0)]);
        Assert.Equal("x.mp3  ·  2 copies  ·  wasted 2 KB", GroupHeader.Build(g, MatchProperties.Name));
        WithLanguage(AppLanguage.Spanish, () =>
            Assert.Equal("x.mp3  ·  2 copias  ·  desperdiciado: 2 KB", GroupHeader.Build(g, MatchProperties.Name)));
    }
}

public sealed class AppSettingsTests
{
    [Fact]
    public void Settings_round_trip_and_defaults()
    {
        using var t = new TempDir();
        var fresh = AppSettings.Load(t.Root);
        Assert.Null(fresh.Language);
        Assert.False(fresh.ShortcutDontAsk);

        Assert.True(new AppSettings { Language = "es", ShortcutDontAsk = true }.Save(t.Root));
        var loaded = AppSettings.Load(t.Root);
        Assert.Equal("es", loaded.Language);
        Assert.True(loaded.ShortcutDontAsk);
        Assert.Contains("\"language\": \"es\"", File.ReadAllText(AppSettings.PathIn(t.Root)));
    }

    [Fact]
    public void A_broken_settings_file_falls_back_to_defaults()
    {
        using var t = new TempDir();
        File.WriteAllText(AppSettings.PathIn(t.Root), "{ not json");
        var s = AppSettings.Load(t.Root);
        Assert.Null(s.Language);
    }
}

public sealed class ShortcutTests
{
    [Fact]
    public void Creates_a_shortcut_and_finds_it_by_target()
    {
        using var t = new TempDir();
        var exe = t.File(@"App\Fake.exe", "not really an exe");
        var desktop = t.Dir("Desktop");

        var lnk = Shortcut.CreateOnDesktop(exe, "Duplicate File Remover", "test", desktop);
        Assert.Equal(Path.Combine(desktop, "Duplicate File Remover.lnk"), lnk);
        Assert.True(File.Exists(lnk));
        Assert.Equal(exe, Shortcut.GetTarget(lnk), ignoreCase: true);
        Assert.Equal(lnk, Shortcut.FindShortcutTo(exe, [desktop]));

        // The name is taken (e.g. by a shortcut to another copy of the app): "name (2).lnk".
        var second = Shortcut.CreateOnDesktop(exe, "Duplicate File Remover", "test", desktop);
        Assert.Equal(Path.Combine(desktop, "Duplicate File Remover (2).lnk"), second);

        Assert.Null(Shortcut.FindShortcutTo(t.File(@"App\Other.exe", "x"), [desktop]));
        Assert.Null(Shortcut.GetTarget(t.File(@"Desktop\broken.lnk", "garbage")));
    }
}
