using DupRemover.Core;

namespace DupRemover.Core.Tests;

public class BaseMergerTests
{
    private sealed class FakeRemover : IFileRemover
    {
        public List<string> Recycled { get; } = [];
        public List<string> Permanent { get; } = [];
        public void Recycle(string path) { Recycled.Add(path); File.Delete(path); }
        public void DeletePermanently(string path) { Permanent.Add(path); File.Delete(path); }
    }

    private sealed class Policy(Func<string, string?> f) : IRecycleBinPolicy
    {
        public LocText? GetPermanentReason(string path, long size) => f(path) is string s ? LocText.Raw(s) : null;
    }

    private static (BaseMergePlan plan, BaseMergeReport report, FakeRemover remover) Merge(
        string basePath, IReadOnlyList<string> folders, ISet<string>? skipped = null,
        Action<BaseMergePlan>? beforeExecute = null, Func<string, string?>? policy = null, ISet<string>? approved = null)
    {
        var remover = new FakeRemover();
        var m = new BaseMerger(remover, new Policy(policy ?? (_ => null)));
        var plan = m.Analyze(basePath, folders, skipped ?? new HashSet<string>(), new DeletionProgress(), CancellationToken.None);
        beforeExecute?.Invoke(plan);
        var log = Path.Combine(Path.GetTempPath(), $"bm_{Guid.NewGuid():N}.txt");
        var report = m.Execute(plan, approved ?? new HashSet<string>(), log, new DeletionProgress(), CancellationToken.None);
        File.Delete(log);
        return (plan, report, remover);
    }

    [Fact]
    public void Other_folder_is_folded_into_base_and_deleted()
    {
        using var t = new TempDir();
        var b = t.Dir(@"D\Music");
        var baseA = t.File(@"D\Music\Album1\a.wav", "A");
        var other = t.Dir(@"E\Backup\Music");
        var otherA = t.File(@"E\Backup\Music\Album1\a.wav", "A");
        t.File(@"E\Backup\Music\Album1\b.wav", "B");
        t.File(@"E\Backup\Music\Album2\c.wav", "C");
        var hidden = t.File(@"E\Backup\Music\Album2\desktop.ini", "ini");
        File.SetAttributes(hidden, FileAttributes.Hidden);

        var (_, report, remover) = Merge(b, [other]);

        Assert.Equal([otherA], remover.Recycled);                                  // already in BASE
        Assert.Equal("A", File.ReadAllText(baseA));                                // BASE untouched
        Assert.Equal("B", File.ReadAllText(Path.Combine(b, @"Album1\b.wav")));     // moved in, same relative path
        Assert.Equal("C", File.ReadAllText(Path.Combine(b, @"Album2\c.wav")));
        Assert.True(File.Exists(Path.Combine(b, @"Album2\desktop.ini")));          // files the scan ignores too
        Assert.False(Directory.Exists(other));                                     // deleted once empty
        Assert.Empty(report.KeptFolders);
    }

    [Fact]
    public void Copy_anywhere_in_base_counts_as_existing()
    {
        using var t = new TempDir();
        var b = t.Dir("base");
        t.File(@"base\Old\Somewhere\a.wav", "same");
        var other = t.Dir("other");
        var src = t.File(@"other\Album1\a.wav", "same");

        var (plan, _, remover) = Merge(b, [other]);

        Assert.Equal(BaseAction.DeleteRedundant, Assert.Single(plan.Items).Action);
        Assert.Equal([src], remover.Recycled);
        Assert.False(File.Exists(Path.Combine(b, @"Album1\a.wav")));
    }

    [Fact]
    public void Same_name_and_size_but_different_content_is_not_existing()
    {
        using var t = new TempDir();
        var b = t.Dir("base");
        var baseFile = t.File(@"base\Album\a.wav", "AAAA");
        var other = t.Dir("other");
        t.File(@"other\Album\a.wav", "BBBB");

        var (plan, _, remover) = Merge(b, [other]);

        Assert.Empty(remover.Recycled);
        var item = Assert.Single(plan.Items);
        Assert.Equal(BaseAction.MoveIn, item.Action);
        Assert.True(item.Renamed);
        Assert.Equal("AAAA", File.ReadAllText(baseFile));                            // BASE wins its name
        Assert.Equal("BBBB", File.ReadAllText(Path.Combine(b, @"Album\a (2).wav"))); // nothing lost
        Assert.False(Directory.Exists(other));
    }

    [Fact]
    public void Identical_new_files_in_two_folders_move_in_once()
    {
        using var t = new TempDir();
        var b = t.Dir("base");
        var o1 = t.Dir("o1");
        var o2 = t.Dir("o2");
        t.File(@"o1\x\new.wav", "N");
        var second = t.File(@"o2\y\new.wav", "N");

        var (_, report, remover) = Merge(b, [o1, o2]);

        Assert.Single(report.Moved);
        Assert.Equal([second], remover.Recycled);
        Assert.False(Directory.Exists(o1));
        Assert.False(Directory.Exists(o2));
    }

    [Fact]
    public void Skipped_group_files_stay_and_their_folder_is_kept()
    {
        using var t = new TempDir();
        var b = t.Dir("base");
        t.File(@"base\a.wav", "A");
        var other = t.Dir("other");
        var keep = t.File(@"other\a.wav", "A");
        t.File(@"other\b.wav", "B");

        var (_, report, remover) = Merge(b, [other], skipped: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { keep });

        Assert.Empty(remover.Recycled);
        Assert.True(File.Exists(keep));
        Assert.True(File.Exists(Path.Combine(b, "b.wav")));
        Assert.Equal(other, Assert.Single(report.KeptFolders).Path);
    }

    [Fact]
    public void Base_copy_changed_after_analysis_blocks_the_delete()
    {
        using var t = new TempDir();
        var b = t.Dir("base");
        var baseFile = t.File(@"base\a.wav", "same");
        var other = t.Dir("other");
        var src = t.File(@"other\a.wav", "same");

        var (_, report, remover) = Merge(b, [other], beforeExecute: _ => File.WriteAllText(baseFile, "diff"));

        Assert.Empty(remover.Recycled);
        Assert.True(File.Exists(src));
        Assert.Contains("Re-check against BASE failed", Assert.Single(report.Skipped).Reason);
        Assert.Single(report.KeptFolders);
    }

    [Fact]
    public void Permanent_delete_only_when_approved()
    {
        using var t = new TempDir();
        var b = t.Dir("base");
        t.File(@"base\a.wav", "same");
        var other = t.Dir("other");
        var src = t.File(@"other\a.wav", "same");
        string? Pol(string p) => p == src ? "removable" : null;

        var (plan1, r1, rem1) = Merge(b, [other], policy: Pol);
        Assert.Equal(src, Assert.Single(plan1.Permanent).Path);
        Assert.Empty(rem1.Permanent);
        Assert.True(File.Exists(src));

        var (_, r2, rem2) = Merge(b, [other], policy: Pol, approved: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { src });
        Assert.Equal([src], rem2.Permanent);
        Assert.Equal(DeletionMethod.Permanent, Assert.Single(r2.Deleted).Method);
    }

    [Fact]
    public void Read_only_files_are_handled()
    {
        using var t = new TempDir();
        var b = t.Dir("base");
        t.File(@"base\a.wav", "same");
        var other = t.Dir("other");
        File.SetAttributes(t.File(@"other\a.wav", "same"), FileAttributes.ReadOnly);
        File.SetAttributes(t.File(@"other\b.wav", "new"), FileAttributes.ReadOnly);

        var (_, report, _) = Merge(b, [other]);

        Assert.Single(report.Deleted);
        Assert.Single(report.Moved);
        Assert.False(Directory.Exists(other));
    }

    [Fact]
    public void Nested_copies_inside_base_are_removed_and_base_copy_kept()
    {
        // (1) D:\Music\StateofGrace.mp3  (2) D:\Music\Music\StateofGrace.mp3  (3) D:\Music\Music\music\StateofGrace.mp3
        using var t = new TempDir();
        var b = t.Dir("Music");
        var one = t.File(@"Music\StateofGrace.mp3", "song");
        var two = t.File(@"Music\Music\StateofGrace.mp3", "song");
        var three = t.File(@"Music\Music\music\StateofGrace.mp3", "song");
        var nested = Path.Combine(b, "Music");

        var (plan, report, remover) = Merge(b, [nested]);

        Assert.All(plan.Items, i => Assert.Equal(BaseAction.DeleteRedundant, i.Action));
        Assert.All(plan.Items, i => Assert.Equal(one, i.Target));     // matched against (1), never each other
        Assert.Equal(new[] { two, three }.Order(), remover.Recycled.Order());
        Assert.Equal("song", File.ReadAllText(one));
        Assert.False(Directory.Exists(nested));
        Assert.Empty(report.KeptFolders);
    }

    [Fact]
    public void Nested_folder_new_files_move_up_one_level()
    {
        using var t = new TempDir();
        var b = t.Dir("Music");
        t.File(@"Music\Music\Album\new.mp3", "new");
        var nested = Path.Combine(b, "Music");

        Merge(b, [nested]);

        Assert.Equal("new", File.ReadAllText(Path.Combine(b, @"Album\new.mp3")));
        Assert.False(Directory.Exists(nested));
    }

    [Fact]
    public void Target_inside_the_merged_folder_drops_repeated_levels()
    {
        // D:\Music\Music\music\other.mp3 → D:\Music\music\other.mp3 is D:\Music\Music\other.mp3 (inside the
        // folder being emptied), so the repeated level is dropped: D:\Music\other.mp3; a different file there → "(2)".
        using var t = new TempDir();
        var b = t.Dir("Music");
        var nested = Path.Combine(b, "Music");
        Assert.Equal(Path.Combine(b, "other.mp3"),
            BaseMerger.TargetInBase(b, nested, Path.Combine(nested, @"music\other.mp3"), [nested]));

        t.File(@"Music\other.mp3", "different");
        t.File(@"Music\Music\music\other.mp3", "mine");
        var (plan, _, _) = Merge(b, [nested]);

        var item = Assert.Single(plan.Items);
        Assert.Equal(Path.Combine(b, "other (2).mp3"), item.Target);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(b, "other (2).mp3")));
        Assert.Equal("different", File.ReadAllText(Path.Combine(b, "other.mp3")));
        Assert.False(Directory.Exists(nested));
    }

    [Fact]
    public void Two_copies_only_inside_the_nested_folder_end_up_as_one_in_base()
    {
        using var t = new TempDir();
        var b = t.Dir("Music");
        t.File(@"Music\Music\a.mp3", "only here");
        t.File(@"Music\Music\x\a.mp3", "only here");
        var nested = Path.Combine(b, "Music");

        var (_, report, remover) = Merge(b, [nested]);

        Assert.Single(report.Moved);
        Assert.Single(remover.Recycled);
        Assert.Equal("only here", File.ReadAllText(Path.Combine(b, "a.mp3")));
        Assert.False(Directory.Exists(nested));
    }

    [Fact]
    public void Folders_inside_base_are_never_suggested()
    {
        using var t = new TempDir();
        var b = t.Dir("Music");
        var nested = t.Dir(@"Music\Music");
        var groups = new List<IReadOnlyList<string>> { new[] { Path.Combine(b, "a.mp3"), Path.Combine(nested, "a.mp3") } };
        Assert.Empty(BaseMerger.SuggestFolders(b, groups));
    }

    [Fact]
    public void Unsafe_folders_are_rejected()
    {
        using var t = new TempDir();
        var b = t.Dir(@"base\inner");
        b = Path.GetDirectoryName(b)!;
        Assert.Null(BaseMerger.ValidateFolder(b, Path.Combine(b, "inner")));   // inside BASE: allowed now
        Assert.Contains("Contains BASE", BaseMerger.ValidateFolder(b, t.Root));
        Assert.Contains("BASE folder", BaseMerger.ValidateFolder(b, b));
        Assert.Contains("drive root", BaseMerger.ValidateFolder(b, Path.GetPathRoot(b)!));
        Assert.Null(BaseMerger.ValidateFolder(b, t.Dir("elsewhere")));
    }

    [Fact]
    public void Suggestions_are_parents_of_outside_copies_of_base_files()
    {
        using var t = new TempDir();
        var b = t.Dir("base");
        var o1 = t.Dir(@"o\Album1");
        var o1sub = t.Dir(@"o\Album1\Disc2");
        var lonely = t.Dir("lonely");
        var groups = new List<IReadOnlyList<string>>
        {
            new[] { Path.Combine(b, "a.wav"), Path.Combine(o1, "a.wav") },
            new[] { Path.Combine(b, "c.wav"), Path.Combine(o1sub, "c.wav") },     // nested → collapsed into Album1
            new[] { Path.Combine(lonely, "x.wav"), Path.Combine(lonely, "y.wav") }, // no BASE copy → not suggested
        };
        Assert.Equal([o1], BaseMerger.SuggestFolders(b, groups));
    }

    [Fact]
    public void Free_name_counts_up()
    {
        using var t = new TempDir();
        var p = t.File("a.wav", "1");
        t.File("a (2).wav", "2");
        Assert.Equal(Path.Combine(t.Root, "a (3).wav"), BaseMerger.FreeName(p));
    }
}

public class FileRemovalTests
{
    [Fact]
    public void Long_path_is_never_recyclable()
    {
        var path = @"C:\" + new string('a', 300);
        Assert.Contains("260", new RecycleBinInfo().GetPermanentReason(path, 1)?.ToString());
    }

    [Fact]
    public void Writable_check_reports_missing_folder()
    {
        Assert.NotNull(AppFolder.CheckWritable(@"C:\definitely\not\here\" + Guid.NewGuid()));
        using var t = new TempDir();
        Assert.Null(AppFolder.CheckWritable(t.Root));
    }

    [Fact]
    public void Verifier_detects_content_change_and_same_physical_file()
    {
        using var t = new TempDir();
        var a = t.File("a.bin", "same");
        var b = t.File("b.bin", "same");
        var v = new FileVerifier();
        Assert.Null(v.Verify(a, b, MatchProperties.Content, CancellationToken.None).Failure);
        File.WriteAllText(b, "diff");
        Assert.Contains("SHA-1", v.Verify(a, b, MatchProperties.Content, CancellationToken.None).Failure?.ToString());
        Assert.Contains("same physical file", v.Verify(a, a, MatchProperties.Content, CancellationToken.None).Failure?.ToString());
    }
}
