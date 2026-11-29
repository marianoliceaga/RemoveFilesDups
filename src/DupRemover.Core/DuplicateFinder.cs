using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace DupRemover.Core;

public delegate string FileHasher(string path, Action<long> onBytes, CancellationToken ct);

/// <summary>Groups files that match on ALL checked properties. SHA-1 is computed only for files already matching on every other property and size.</summary>
public static class DuplicateFinder
{
    public static List<DuplicateGroup> Find(
        IReadOnlyList<FileRecord> files,
        MatchProperties props,
        ComparisonScope scope,
        FileHasher hasher,
        Action<SkippedItem> onSkipped,
        ScanProgress? progress,
        CancellationToken ct)
    {
        if (props == MatchProperties.None) return [];
        bool content = props.HasFlag(MatchProperties.Content);

        var candidates = files
            .GroupBy(f => MetadataKey(f, props, scope), StringComparer.Ordinal)
            .Where(g => g.Count() >= 2)
            .Select(g => g.ToList())
            .ToList();

        if (content)
        {
            var toHash = candidates.SelectMany(g => g).ToList();
            progress?.StartPhase(ScanPhase.Hashing, toHash.Sum(f => f.Size));
            var failed = HashAll(toHash, hasher, onSkipped, progress, ct);

            candidates = candidates
                .SelectMany(g => g.Where(f => !failed.ContainsKey(f))
                                  .GroupBy(f => f.Sha1!, StringComparer.Ordinal)
                                  .Where(h => h.Count() >= 2)
                                  .Select(h => h.ToList()))
                .ToList();
        }

        progress?.StartPhase(ScanPhase.Grouping, 0);
        return candidates
            .Select(g => new DuplicateGroup(g.OrderBy(f => f.Path, PathUtil.Comparer).ToList()))
            .OrderByDescending(g => g.WastedSize)
            .ThenBy(g => g.Files[0].Path, PathUtil.Comparer)
            .ToList();
    }

    internal static string MetadataKey(FileRecord f, MatchProperties props, ComparisonScope scope)
    {
        var sb = new StringBuilder();
        if (scope == ComparisonScope.WithinEachSource) sb.Append(f.SourceIndex).Append('|');
        if (props.HasFlag(MatchProperties.Name)) sb.Append(f.BaseName.ToUpperInvariant()).Append('|');
        if (props.HasFlag(MatchProperties.Extension)) sb.Append(f.Extension.ToUpperInvariant()).Append('|');
        // Content implies equal size, so size is a prerequisite for hashing.
        if (props.HasFlag(MatchProperties.Size) || props.HasFlag(MatchProperties.Content)) sb.Append(f.Size).Append('|');
        return sb.ToString();
    }

    /// <summary>Hashes files, one queue per volume (2 readers each) so spinning disks aren't thrashed.</summary>
    private static ConcurrentDictionary<FileRecord, bool> HashAll(List<FileRecord> files, FileHasher hasher,
        Action<SkippedItem> onSkipped, ScanProgress? progress, CancellationToken ct)
    {
        var failed = new ConcurrentDictionary<FileRecord, bool>();
        var byVolume = files.GroupBy(f => Path.GetPathRoot(f.Path) ?? "", StringComparer.OrdinalIgnoreCase);
        var tasks = byVolume.Select(vol => Task.Run(() =>
            Parallel.ForEach(vol, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct }, f =>
            {
                if (progress != null) progress.CurrentPath = f.Path;
                try
                {
                    f.Sha1 = hasher(f.Path, n => progress?.AddProcessed(n), ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    failed[f] = true;
                    onSkipped(new SkippedItem(f.Path, FileProbe.DescribeReadError(e)));
                }
            }), ct)).ToArray();
        try { Task.WaitAll(tasks, ct); }
        catch (AggregateException ae) when (ae.InnerExceptions.All(e => e is OperationCanceledException))
        {
            throw new OperationCanceledException(ct);
        }
        ct.ThrowIfCancellationRequested();
        return failed;
    }

    /// <summary>Full-file SHA-1, lower-case hex.</summary>
    public static string ComputeSha1(string path, Action<long> onBytes, CancellationToken ct)
    {
        const int BufSize = 1 << 20;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            1, FileOptions.SequentialScan);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buf = ArrayPool<byte>.Shared.Rent(BufSize);
        try
        {
            int n;
            while ((n = fs.Read(buf, 0, BufSize)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                sha.AppendData(buf, 0, n);
                onBytes(n);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }
}
