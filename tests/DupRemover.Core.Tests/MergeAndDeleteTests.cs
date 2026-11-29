using DupRemover.Core;

namespace DupRemover.Core.Tests;

public class PreferredLocationRuleTests
{
    private static readonly string[] Files = [@"C:\Photos\a.jpg", @"D:\Backup\a.jpg", @"D:\Backup\old\a.jpg"];

    [Fact]
    public void First_location_with_exactly_one_copy_wins()
    {
        var r = PreferredLocationRule.Evaluate(Files, [@"E:\", @"C:\Photos", @"D:\"]);
        Assert.Equal(0, r.KeepIndex);
    }

    [Fact]
    public void First_location_with_two_copies_flags_group_even_if_later_location_has_one()
    {
        var r = PreferredLocationRule.Evaluate(Files, [@"D:\Backup", @"C:\"]);
        Assert.True(r.NeedsManualPick);
        Assert.Contains("2 copies", r.FlagReason);
    }

    [Fact]
    public void No_location_with_copy_flags_group()
    {
        var r = PreferredLocationRule.Evaluate(Files, [@"E:\"]);
        Assert.True(r.NeedsManualPick);
    }

    [Fact]
    public void Containment_is_any_depth_and_not_prefix_of_name()
    {
        Assert.Equal(2, PreferredLocationRule.Evaluate(Files, [@"D:\Backup\old"]).KeepIndex);
        Assert.True(PreferredLocationRule.Evaluate([@"C:\Photos2\a.jpg"], [@"C:\Photos"]).NeedsManualPick);
    }
}

public class SafeDeleterTests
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
        public string? GetPermanentReason(string path, long size) => f(path);
    }

    private static FileRecord Rec(string path) => new(path, new FileInfo(path).Length, File.GetLastWriteTimeUtc(path), 0);

    private static (DeletionReport report, FakeRemover remover, string log) Run(TempDir t, IReadOnlyList<GroupPlan> plans,
        MatchProperties props, Func<string, string?>? policy = null, ISet<string>? approved = null)
    {
        var remover = new FakeRemover();
        var deleter = new SafeDeleter(remover, new Policy(policy ?? (_ => null)));
        var log = Path.Combine(t.Root, "log.txt");
        var report = deleter.Run(plans, props, approved ?? new HashSet<string>(), log, new DeletionProgress(), CancellationToken.None);
        return (report, remover, log);
    }

    [Fact]
    public void Deletes_verified_copy_and_logs_it()
    {
        using var t = new TempDir();
        var keep = t.File(@"a\x.txt", "same");
        var del = t.File(@"b\x.txt", "same");
        var (report, remover, log) = Run(t, [new GroupPlan(Rec(keep), [Rec(del)])], MatchProperties.Content | MatchProperties.Name);
        Assert.Equal([del], remover.Recycled);
        Assert.True(File.Exists(keep));
        Assert.Contains(del, File.ReadAllText(log));
        Assert.Single(report.Deleted);
    }

    [Fact]
    public void Changed_content_is_skipped()
    {
        using var t = new TempDir();
        var keep = t.File(@"a\x.txt", "same");
        var del = t.File(@"b\x.txt", "same");
        var plan = new GroupPlan(Rec(keep), [Rec(del)]);
        File.WriteAllText(del, "diff");   // same size, different content
        var (report, remover, log) = Run(t, [plan], MatchProperties.Content);
        Assert.Empty(remover.Recycled);
        Assert.Contains("SHA-1", Assert.Single(report.Skipped).Reason);
        Assert.Contains("SKIPPED", File.ReadAllText(log));
    }

    [Fact]
    public void Size_only_scan_does_not_rehash()
    {
        using var t = new TempDir();
        var keep = t.File(@"a\x.txt", "aaaa");
        var del = t.File(@"b\y.txt", "bbbb");
        var (report, remover, _) = Run(t, [new GroupPlan(Rec(keep), [Rec(del)])], MatchProperties.Size);
        Assert.Single(remover.Recycled);
    }

    [Fact]
    public void Missing_kept_file_skips_whole_group()
    {
        using var t = new TempDir();
        var keep = t.File(@"a\x.txt", "same");
        var d1 = t.File(@"b\x.txt", "same");
        var d2 = t.File(@"c\x.txt", "same");
        var plan = new GroupPlan(Rec(keep), [Rec(d1), Rec(d2)]);
        File.Delete(keep);
        var (report, remover, _) = Run(t, [plan], MatchProperties.Content);
        Assert.Empty(remover.Recycled);
        Assert.Equal(2, report.Skipped.Count);
        Assert.True(File.Exists(d1) && File.Exists(d2));
    }

    [Fact]
    public void Permanent_only_when_approved()
    {
        using var t = new TempDir();
        var keep = t.File(@"a\x.txt", "same");
        var del = t.File(@"b\x.txt", "same");
        string? Pol(string p) => p == del ? "removable" : null;

        var (r1, rem1, _) = Run(t, [new GroupPlan(Rec(keep), [Rec(del)])], MatchProperties.Size, Pol);
        Assert.Empty(rem1.Permanent);
        Assert.Single(r1.Skipped);
        Assert.True(File.Exists(del));

        var (r2, rem2, _) = Run(t, [new GroupPlan(Rec(keep), [Rec(del)])], MatchProperties.Size, Pol,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { del });
        Assert.Equal([del], rem2.Permanent);
        Assert.Equal(DeletionMethod.Permanent, Assert.Single(r2.Deleted).Method);
    }

    [Fact]
    public void Read_only_file_is_deleted()
    {
        using var t = new TempDir();
        var keep = t.File(@"a\x.txt", "same");
        var del = t.File(@"b\x.txt", "same");
        File.SetAttributes(del, FileAttributes.ReadOnly);
        var (report, _, _) = Run(t, [new GroupPlan(Rec(keep), [Rec(del)])], MatchProperties.Content);
        Assert.Single(report.Deleted);
        Assert.False(File.Exists(del));
    }

    [Fact]
    public void Summary_flags_permanent_files()
    {
        using var t = new TempDir();
        var keep = t.File(@"a\x.txt", "same");
        var del = t.File(@"b\x.txt", "same");
        var deleter = new SafeDeleter(new FakeRemover(), new Policy(p => p == del ? "no bin" : null));
        var s = deleter.Summarize([new GroupPlan(Rec(keep), [Rec(del)])], groupsSkipped: 3);
        Assert.Equal(1, s.FileCount);
        Assert.Equal(4, s.TotalBytes);
        Assert.Equal(3, s.GroupsSkipped);
        Assert.Equal(del, Assert.Single(s.Permanent).Path);
    }

    [Fact]
    public void Long_path_is_never_recyclable()
    {
        var path = @"C:\" + new string('a', 300);
        Assert.Contains("260", new RecycleBinInfo().GetPermanentReason(path, 1));
    }

    [Fact]
    public void Writable_check_reports_missing_folder()
    {
        Assert.NotNull(AppFolder.CheckWritable(@"C:\definitely\not\here\" + Guid.NewGuid()));
        using var t = new TempDir();
        Assert.Null(AppFolder.CheckWritable(t.Root));
    }
}
