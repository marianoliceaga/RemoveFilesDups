using System.Runtime.InteropServices;
using DupRemover.Core;

namespace DupRemover.Core.Tests;

public class ScannerTests
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newFile, string existing, IntPtr sa);

    private static ScanResult Scan(IEnumerable<SourceDefinition> sources, MatchProperties p,
        ScanFilters? filters = null, ComparisonScope scope = ComparisonScope.AllSources) =>
        new Scanner().Run(new ScanOptions { Sources = sources.ToList(), Properties = p, Scope = scope, Filters = filters ?? new ScanFilters() },
            new ScanProgress(), CancellationToken.None);

    [Fact]
    public void Finds_content_duplicates_and_reports_real_sha1()
    {
        using var t = new TempDir();
        t.File(@"a\one.txt", "hello");
        t.File(@"b\two.txt", "hello");
        t.File(@"c\three.txt", "hellO");
        var r = Scan([new SourceDefinition(t.Root, [])], MatchProperties.Content);
        var g = Assert.Single(r.Groups);
        Assert.Equal(2, g.Files.Count);
        Assert.Equal("aaf4c61ddcc5e8a2dabede0f3b482cd9aea9434d", g.Files[0].Sha1);   // SHA-1("hello")
    }

    [Fact]
    public void Zero_byte_files_ignored_by_default_but_allowed_with_min_zero()
    {
        using var t = new TempDir();
        t.File(@"a\e1", "");
        t.File(@"b\e2", "");
        Assert.Empty(Scan([new SourceDefinition(t.Root, [])], MatchProperties.Size).Groups);
        Assert.Single(Scan([new SourceDefinition(t.Root, [])], MatchProperties.Size, new ScanFilters { MinSize = 0 }).Groups);
    }

    [Fact]
    public void Hidden_files_skipped_by_default()
    {
        using var t = new TempDir();
        t.File(@"a\x.txt", "1");
        var h = t.File(@"b\x.txt", "1");
        File.SetAttributes(h, FileAttributes.Hidden);
        Assert.Empty(Scan([new SourceDefinition(t.Root, [])], MatchProperties.Name).Groups);
        Assert.Single(Scan([new SourceDefinition(t.Root, [])], MatchProperties.Name, new ScanFilters { SkipHidden = false }).Groups);
    }

    [Fact]
    public void Exclusions_and_extension_filters_apply()
    {
        using var t = new TempDir();
        t.File(@"a\x.jpg", "1");
        t.File(@"b\x.jpg", "1");
        t.File(@"skip\x.jpg", "1");
        t.File(@"a\y.tmp", "2");
        t.File(@"b\y.tmp", "2");
        var src = new SourceDefinition(t.Root, [Path.Combine(t.Root, "skip")]);
        var r = Scan([src], MatchProperties.Size, new ScanFilters { ExcludeExtensions = ScanFilters.ParseExtensions("tmp") });
        var g = Assert.Single(r.Groups);
        Assert.Equal(2, g.Files.Count);
        Assert.DoesNotContain(g.Files, f => f.Path.Contains(@"\skip\"));
    }

    [Fact]
    public void Nested_source_files_belong_only_to_inner_source()
    {
        using var t = new TempDir();
        t.File(@"outer.txt", "same");
        t.File(@"inner\i1.txt", "same");
        t.File(@"inner\i2.txt", "same");
        var inner = Path.Combine(t.Root, "inner");
        var r = Scan([new SourceDefinition(t.Root, []), new SourceDefinition(inner, [])], MatchProperties.Content,
            scope: ComparisonScope.WithinEachSource);
        var g = Assert.Single(r.Groups);
        Assert.All(g.Files, f => Assert.StartsWith(inner, f.Path));
        Assert.All(g.Files, f => Assert.Equal(1, f.SourceIndex));
    }

    [Fact]
    public void Hard_linked_files_are_skipped_with_reason()
    {
        using var t = new TempDir();
        var a = t.File(@"a\x.txt", "data");
        var link = Path.Combine(t.Root, @"b\x.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Assert.True(CreateHardLinkW(link, a, IntPtr.Zero));
        var r = Scan([new SourceDefinition(t.Root, [])], MatchProperties.Name);
        Assert.Empty(r.Groups);
        Assert.Equal(2, r.Skipped.Count(s => s.Reason.Contains("hard links")));
    }

    [Fact]
    public void Long_paths_are_supported()
    {
        using var t = new TempDir();
        var deep = string.Join('\\', Enumerable.Repeat(new string('d', 50), 6));   // > 300 chars total
        var p1 = t.File(Path.Combine(deep, "long1.txt"), "x");
        var p2 = t.File(Path.Combine(deep, "sub", "long1.txt"), "x");
        Assert.True(p1.Length > 260);
        var r = Scan([new SourceDefinition(t.Root, [])], MatchProperties.Content | MatchProperties.Name);
        Assert.Equal(2, Assert.Single(r.Groups).Files.Count);
    }

    [Fact]
    public void Cancellation_throws()
    {
        using var t = new TempDir();
        t.File("a.txt", "1");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => new Scanner().Run(
            new ScanOptions { Sources = [new SourceDefinition(t.Root, [])], Properties = MatchProperties.Size },
            new ScanProgress(), cts.Token));
    }
}
