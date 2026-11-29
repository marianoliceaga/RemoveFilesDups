using DupRemover.Core;

namespace DupRemover.Core.Tests;

public class FolderMergerTests
{
    private sealed class FakeRemover : IFileRemover
    {
        public List<string> Recycled { get; } = [];
        public void Recycle(string path) { Recycled.Add(path); File.Delete(path); }
        public void DeletePermanently(string path) => File.Delete(path);
    }

    private sealed class NoPermanent : IRecycleBinPolicy
    {
        public string? GetPermanentReason(string path, long size) => null;
    }

    private static (FolderMovePlan plan, FolderMoveReport report, FakeRemover remover) MoveAll(
        string origin, string dest, MatchProperties props = MatchProperties.Content, Action<FolderMovePlan>? beforeExecute = null)
    {
        var remover = new FakeRemover();
        var m = new FolderMerger(remover, new NoPermanent());
        var plan = m.Analyze(origin, dest, props, new DeletionProgress(), CancellationToken.None);
        beforeExecute?.Invoke(plan);
        var log = Path.Combine(Path.GetTempPath(), $"fm_{Guid.NewGuid():N}.txt");
        var report = m.Execute(plan, props, new HashSet<string>(), log, new DeletionProgress(), CancellationToken.None);
        File.Delete(log);
        return (plan, report, remover);
    }

    [Fact]
    public void Nested_music_folder_is_folded_into_destination()
    {
        // ...\D\Music\Music\Hecho en la Sexta\*.wav  →  ...\D\Music\Hecho en la Sexta\*.wav
        using var t = new TempDir();
        var music = t.Dir(@"D\Music");
        var origin = Path.Combine(music, "Music");
        t.File(@"D\Music\Music\Hecho en la Sexta\01.wav", "track1");
        t.File(@"D\Music\Music\Hecho en la Sexta\02.wav", "track2");
        t.File(@"D\Music\Music\ExcellentTechno\x.wav", "techno");
        t.Dir(@"D\Music\Music\ExcellentTechno\empty");
        var hidden = t.File(@"D\Music\Music\ExcellentTechno\desktop.ini", "h");
        File.SetAttributes(hidden, FileAttributes.Hidden);

        var (_, report, _) = MoveAll(origin, music);

        Assert.True(File.Exists(Path.Combine(music, @"Hecho en la Sexta\01.wav")));
        Assert.True(File.Exists(Path.Combine(music, @"Hecho en la Sexta\02.wav")));
        Assert.True(File.Exists(Path.Combine(music, @"ExcellentTechno\x.wav")));
        Assert.True(File.Exists(Path.Combine(music, @"ExcellentTechno\desktop.ini")));   // hidden files move too
        Assert.False(Directory.Exists(origin));
        Assert.True(report.OriginRemoved);
        Assert.Equal(4, report.Moved.Count);
        Assert.Equal("track1", File.ReadAllText(Path.Combine(music, @"Hecho en la Sexta\01.wav")));
    }

    [Fact]
    public void Duplicate_at_destination_is_kept_and_origin_copy_recycled()
    {
        using var t = new TempDir();
        var dest = t.Dir("dest");
        var src = t.File(@"origin\Album\a.wav", "same");
        var kept = t.File(@"dest\Album\a.wav", "same");

        var (plan, report, remover) = MoveAll(Path.Combine(t.Root, "origin"), dest);

        Assert.Equal(MoveAction.DeleteDuplicate, Assert.Single(plan.Items).Action);
        Assert.Equal([src], remover.Recycled);
        Assert.True(File.Exists(kept));
        Assert.True(report.OriginRemoved);
    }

    [Fact]
    public void Different_file_with_same_name_stays_and_origin_is_kept()
    {
        using var t = new TempDir();
        var dest = t.Dir("dest");
        var src = t.File(@"origin\Album\a.wav", "version A");
        t.File(@"dest\Album\a.wav", "version B");
        t.File(@"origin\Album\b.wav", "moves");

        var (plan, report, remover) = MoveAll(Path.Combine(t.Root, "origin"), dest);

        Assert.Equal(1, plan.Count(MoveAction.Conflict));
        Assert.True(File.Exists(src));
        Assert.Equal("version B", File.ReadAllText(Path.Combine(dest, @"Album\a.wav")));
        Assert.True(File.Exists(Path.Combine(dest, @"Album\b.wav")));
        Assert.Empty(remover.Recycled);
        Assert.False(report.OriginRemoved);
        Assert.True(Directory.Exists(Path.Combine(t.Root, "origin")));
    }

    [Fact]
    public void Duplicate_changed_after_analysis_is_not_deleted()
    {
        using var t = new TempDir();
        var dest = t.Dir("dest");
        var src = t.File(@"origin\a.wav", "same");
        var kept = t.File(@"dest\a.wav", "same");

        var (_, report, remover) = MoveAll(Path.Combine(t.Root, "origin"), dest,
            beforeExecute: _ => File.WriteAllText(kept, "diff"));

        Assert.Empty(remover.Recycled);
        Assert.True(File.Exists(src));
        Assert.Contains("Re-check failed", Assert.Single(report.Skipped).Reason);
    }

    [Fact]
    public void File_appearing_at_target_after_analysis_is_not_overwritten()
    {
        using var t = new TempDir();
        var dest = t.Dir("dest");
        var src = t.File(@"origin\a.wav", "mine");

        var (_, report, _) = MoveAll(Path.Combine(t.Root, "origin"), dest,
            beforeExecute: _ => File.WriteAllText(Path.Combine(dest, "a.wav"), "someone else's"));

        Assert.True(File.Exists(src));
        Assert.Equal("someone else's", File.ReadAllText(Path.Combine(dest, "a.wav")));
        Assert.Single(report.Skipped);
    }

    [Theory]
    [InlineData(@"origin", @"origin\sub", "inside the origin")]
    [InlineData(@"origin", @"origin", "same folder")]
    public void Invalid_pairs_are_rejected(string origin, string dest, string expected)
    {
        using var t = new TempDir();
        t.Dir(@"origin\sub");
        var error = FolderMerger.Validate(Path.Combine(t.Root, origin), Path.Combine(t.Root, dest));
        Assert.Contains(expected, error);
    }

    [Fact]
    public void Moved_record_keeps_hash_and_source()
    {
        var r = new FileRecord(@"C:\a\x.wav", 5, DateTime.UtcNow, 2) { Sha1 = "abc" };
        var m = r.WithPath(@"C:\b\x.wav");
        Assert.Equal(@"C:\b\x.wav", m.Path);
        Assert.Equal("abc", m.Sha1);
        Assert.Equal(2, m.SourceIndex);
    }
}
