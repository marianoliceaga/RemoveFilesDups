using System.IO.Enumeration;

namespace DupRemover.Core;

/// <summary>
/// Walks the sources (no links followed), applies filters, drops hard-linked files, then finds duplicate groups.
/// </summary>
public sealed class Scanner
{
    private readonly FileHasher _hasher;

    public Scanner(FileHasher? hasher = null) => _hasher = hasher ?? DuplicateFinder.ComputeSha1;

    private readonly record struct Entry(string Path, string Name, FileAttributes Attr, long Length, DateTime LastWriteUtc, bool IsDirectory);

    public ScanResult Run(ScanOptions options, ScanProgress progress, CancellationToken ct)
    {
        var skipped = new List<SkippedItem>();
        void Skip(SkippedItem s) { lock (skipped) skipped.Add(s); }

        // Normalize and dedupe sources (tree already dedupes; be defensive).
        var sources = options.Sources
            .GroupBy(s => PathUtil.Normalize(s.Root), PathUtil.Comparer)
            .Select(g => new SourceDefinition(g.Key, g.First().Exclusions.Select(PathUtil.Normalize).ToList()))
            .ToList();
        var sourceRoots = new HashSet<string>(sources.Select(s => s.Root), PathUtil.Comparer);

        // Phase 1: list files.
        progress.StartPhase(ScanPhase.Listing, 0);
        var candidates = new List<FileRecord>();
        for (int i = 0; i < sources.Count; i++)
            Walk(sources[i], i, sourceRoots, options.Filters, candidates, Skip, progress, ct);

        // Phase 2: files with more than one hard link are not compared.
        progress.StartPhase(ScanPhase.CheckingFiles, candidates.Count);
        var keep = new bool[candidates.Count];
        Parallel.For(0, candidates.Count, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, i =>
        {
            var f = candidates[i];
            try
            {
                var id = FileProbe.GetIdentity(f.Path);
                if (id.LinkCount > 1) Skip(new SkippedItem(f.Path, $"Has {id.LinkCount} hard links"));
                else keep[i] = true;
            }
            catch (Exception e) { Skip(new SkippedItem(f.Path, FileProbe.DescribeReadError(e))); }
            progress.AddProcessed(1);
            if ((i & 63) == 0) progress.CurrentPath = f.Path;
        });
        var files = candidates.Where((_, i) => keep[i]).ToList();
        ct.ThrowIfCancellationRequested();

        // Phase 3: group (and hash if File content is checked).
        var groups = DuplicateFinder.Find(files, options.Properties, options.Scope, _hasher, Skip, progress, ct);

        progress.StartPhase(ScanPhase.Done, 0);
        return new ScanResult
        {
            Groups = groups,
            Skipped = skipped.OrderBy(s => s.Path, PathUtil.Comparer).ToList(),
            Properties = options.Properties,
            FilesCompared = files.Count,
        };
    }

    private static void Walk(SourceDefinition src, int sourceIndex, HashSet<string> sourceRoots, ScanFilters filters,
        List<FileRecord> output, Action<SkippedItem> skip, ScanProgress progress, CancellationToken ct)
    {
        var exclusions = new HashSet<string>(src.Exclusions, PathUtil.Comparer);
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = false, IgnoreInaccessible = false,
            AttributesToSkip = 0, ReturnSpecialDirectories = false,
        };

        if (!Directory.Exists(src.Root))
        {
            skip(new SkippedItem(src.Root, "Folder can't be read: it no longer exists"));
            return;
        }

        var stack = new Stack<string>();
        stack.Push(src.Root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            progress.CurrentPath = dir;

            List<Entry> entries;
            try
            {
                entries = new FileSystemEnumerable<Entry>(dir, (ref FileSystemEntry e) => new Entry(
                    e.ToFullPath(), e.FileName.ToString(), e.Attributes, e.Length,
                    e.LastWriteTimeUtc.UtcDateTime, e.IsDirectory), opts).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                skip(new SkippedItem(dir, e is UnauthorizedAccessException
                    ? "Folder can't be read: access denied" : "Folder can't be read: " + e.Message));
                continue;
            }

            var subdirs = new List<string>();
            foreach (var e in entries)
            {
                bool isReparse = (e.Attr & FileAttributes.ReparsePoint) != 0;
                if (e.IsDirectory)
                {
                    if (isReparse)
                    {
                        var kind = FileProbe.GetReparseKind(e.Path);
                        if (kind == ReparseKind.SymbolicLink) { skip(new SkippedItem(e.Path, "Symbolic link to a folder (not followed)")); continue; }
                        if (kind == ReparseKind.JunctionOrMountPoint) { skip(new SkippedItem(e.Path, "Junction or mount point (not followed)")); continue; }
                    }
                    if (FolderLister.AlwaysSkipped.Contains(e.Name)) continue;
                    if (sourceRoots.Contains(e.Path)) continue;   // nested source: its files belong only to it
                    if (exclusions.Contains(e.Path)) continue;
                    subdirs.Add(e.Path);
                    continue;
                }

                if (isReparse && FileProbe.GetReparseKind(e.Path) is ReparseKind.SymbolicLink or ReparseKind.JunctionOrMountPoint)
                {
                    skip(new SkippedItem(e.Path, "Symbolic link (not followed)"));
                    continue;
                }
                if (filters.SkipHidden && (e.Attr & FileAttributes.Hidden) != 0) continue;
                if (filters.SkipSystem && (e.Attr & FileAttributes.System) != 0) continue;
                if (!filters.PassesSize(e.Length)) continue;
                if (!filters.PassesExtension(Path.GetExtension(e.Name).ToLowerInvariant())) continue;
                if (FileProbe.IsCloudOnly(e.Attr))
                {
                    skip(new SkippedItem(e.Path, "Cloud-only file (not downloaded)"));
                    continue;
                }
                output.Add(new FileRecord(e.Path, e.Length, e.LastWriteUtc, sourceIndex));
                progress.AddFound();
            }
            // Push in reverse so folders are walked in name order.
            subdirs.Sort(PathUtil.Comparer);
            for (int i = subdirs.Count - 1; i >= 0; i--) stack.Push(subdirs[i]);
        }
    }
}
