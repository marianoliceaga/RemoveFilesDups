using DupRemover.Core;

namespace DupRemover.Core.Tests;

public class DuplicateFinderTests
{
    private static FileRecord F(string path, long size, int src = 0) => new(path, size, DateTime.UtcNow, src);

    private static List<DuplicateGroup> Find(IReadOnlyList<FileRecord> files, MatchProperties p,
        ComparisonScope scope = ComparisonScope.AllSources, Dictionary<string, string>? hashes = null, List<string>? hashed = null)
    {
        return DuplicateFinder.Find(files, p, scope,
            (path, _, _) => { hashed?.Add(path); return hashes![path]; },
            _ => { }, null, CancellationToken.None);
    }

    [Fact]
    public void Name_is_base_name_without_extension_case_insensitive()
    {
        var files = new[] { F(@"C:\a\Report.docx", 1), F(@"C:\b\report.PDF", 2), F(@"C:\c\other.docx", 1) };
        var g = Assert.Single(Find(files, MatchProperties.Name));
        Assert.Equal(2, g.Files.Count);
    }

    [Fact]
    public void Extension_is_case_insensitive()
    {
        var files = new[] { F(@"C:\a\x.JPG", 1), F(@"C:\b\y.jpg", 2), F(@"C:\c\z.png", 1) };
        var g = Assert.Single(Find(files, MatchProperties.Extension));
        Assert.Equal(2, g.Files.Count);
    }

    [Fact]
    public void All_checked_properties_must_match()
    {
        var files = new[] { F(@"C:\a\x.jpg", 10), F(@"C:\b\x.jpg", 11), F(@"C:\c\x.jpg", 10) };
        var g = Assert.Single(Find(files, MatchProperties.Name | MatchProperties.Extension | MatchProperties.Size));
        Assert.Equal([@"C:\a\x.jpg", @"C:\c\x.jpg"], g.Files.Select(f => f.Path));
    }

    [Fact]
    public void Content_hashes_only_candidates_and_matches_hash_everything()
    {
        var files = new[]
        {
            F(@"C:\a.bin", 100), F(@"C:\b.bin", 100), F(@"C:\c.bin", 100),   // same size; a==b by content
            F(@"C:\lonely.bin", 55),                                         // unique size → never hashed
        };
        var hashes = new Dictionary<string, string> { [@"C:\a.bin"] = "h1", [@"C:\b.bin"] = "h1", [@"C:\c.bin"] = "h2", [@"C:\lonely.bin"] = "h9" };
        var hashed = new List<string>();
        var g = Assert.Single(Find(files, MatchProperties.Content, hashes: hashes, hashed: hashed));
        Assert.Equal([@"C:\a.bin", @"C:\b.bin"], g.Files.Select(f => f.Path));
        Assert.DoesNotContain(@"C:\lonely.bin", hashed);
    }

    [Fact]
    public void Content_with_name_hashes_only_files_matching_name_too()
    {
        var files = new[] { F(@"C:\x\a.bin", 5), F(@"C:\y\a.bin", 5), F(@"C:\z\b.bin", 5) };
        var hashes = files.ToDictionary(f => f.Path, _ => "same");
        var hashed = new List<string>();
        var g = Assert.Single(Find(files, MatchProperties.Content | MatchProperties.Name, hashes: hashes, hashed: hashed));
        Assert.Equal(2, g.Files.Count);
        Assert.DoesNotContain(@"C:\z\b.bin", hashed);
    }

    [Fact]
    public void Within_each_source_never_compares_across_sources()
    {
        var files = new[] { F(@"C:\a\x", 1, 0), F(@"D:\b\x", 1, 1), F(@"D:\c\x", 1, 1) };
        var g = Assert.Single(Find(files, MatchProperties.Name, ComparisonScope.WithinEachSource));
        Assert.All(g.Files, f => Assert.Equal(1, f.SourceIndex));
        Assert.Equal(3, Find(files, MatchProperties.Name).Single().Files.Count);   // all-sources scope sees all three
    }

    [Fact]
    public void Unreadable_file_is_skipped_and_not_grouped()
    {
        var files = new[] { F(@"C:\a", 1), F(@"C:\b", 1), F(@"C:\c", 1) };
        var skipped = new List<SkippedItem>();
        var groups = DuplicateFinder.Find(files, MatchProperties.Content, ComparisonScope.AllSources,
            (p, _, _) => p == @"C:\c" ? throw new UnauthorizedAccessException() : "h",
            skipped.Add, null, CancellationToken.None);
        Assert.Equal(2, Assert.Single(groups).Files.Count);
        Assert.Equal(@"C:\c", Assert.Single(skipped).Path);
    }

    [Fact]
    public void Groups_sorted_by_wasted_space()
    {
        var files = new[] { F(@"C:\s1", 10), F(@"C:\s2", 10), F(@"C:\b1", 1000), F(@"C:\b2", 1000) };
        var groups = Find(files, MatchProperties.Size);
        Assert.Equal(1000, groups[0].Files[0].Size);
    }

    [Fact]
    public void Parse_extensions_accepts_various_forms()
    {
        var set = ScanFilters.ParseExtensions("jpg, .PNG; *.mp4  tiff");
        Assert.Equal(new[] { ".jpg", ".mp4", ".png", ".tiff" }, set.Order());
    }
}
