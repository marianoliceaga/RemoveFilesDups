namespace DupRemover.Core;

[Flags]
public enum MatchProperties { None = 0, Name = 1, Extension = 2, Size = 4, Content = 8 }

public enum ComparisonScope { AllSources, WithinEachSource }

public sealed class ScanFilters
{
    public long MinSize { get; init; } = 1;
    public long? MaxSize { get; init; }
    /// <summary>Lower-case, with leading dot.</summary>
    public IReadOnlySet<string> IncludeExtensions { get; init; } = new HashSet<string>();
    public IReadOnlySet<string> ExcludeExtensions { get; init; } = new HashSet<string>();
    public bool SkipHidden { get; init; } = true;
    public bool SkipSystem { get; init; } = true;

    /// <summary>Parses "jpg, .png; *.mp4" into {".jpg", ".png", ".mp4"}.</summary>
    public static HashSet<string> ParseExtensions(string? text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return set;
        foreach (var raw in text.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var t = raw.Trim().TrimStart('*').TrimStart('.').ToLowerInvariant();
            if (t.Length > 0) set.Add("." + t);
        }
        return set;
    }

    public bool PassesExtension(string extension)
    {
        if (IncludeExtensions.Count > 0 && !IncludeExtensions.Contains(extension)) return false;
        if (ExcludeExtensions.Count > 0 && ExcludeExtensions.Contains(extension)) return false;
        return true;
    }

    public bool PassesSize(long size) => size >= MinSize && (MaxSize is not long max || size <= max);
}

public sealed class ScanOptions
{
    public required IReadOnlyList<SourceDefinition> Sources { get; init; }
    public ComparisonScope Scope { get; init; }
    public MatchProperties Properties { get; init; }
    public ScanFilters Filters { get; init; } = new();
}

public sealed class FileRecord
{
    public FileRecord(string path, long size, DateTime lastWriteUtc, int sourceIndex)
    {
        Path = path;
        var fileName = System.IO.Path.GetFileName(path);
        BaseName = System.IO.Path.GetFileNameWithoutExtension(fileName);
        Extension = System.IO.Path.GetExtension(fileName);
        Size = size;
        LastWriteUtc = lastWriteUtc;
        SourceIndex = sourceIndex;
    }

    public string Path { get; }
    public string BaseName { get; }
    public string Extension { get; }
    public string FileName => System.IO.Path.GetFileName(Path);
    public long Size { get; }
    public DateTime LastWriteUtc { get; }
    public int SourceIndex { get; }
    /// <summary>Lower-case hex; only set when File content was compared.</summary>
    public string? Sha1 { get; set; }

    /// <summary>The same file after it was moved.</summary>
    public FileRecord WithPath(string newPath) => new(newPath, Size, LastWriteUtc, SourceIndex) { Sha1 = Sha1 };
}

/// <param name="Why">Translated when shown, so it follows language changes.</param>
public sealed record SkippedItem(string Path, LocText Why)
{
    public string Reason => Why.ToString();
}

public sealed class DuplicateGroup
{
    public DuplicateGroup(List<FileRecord> files) => Files = files;
    public List<FileRecord> Files { get; }
    public long TotalSize => Files.Sum(f => f.Size);
    /// <summary>Space freed by keeping only one file (at least: assumes the largest one is kept).</summary>
    public long WastedSize => Files.Count < 2 ? 0 : TotalSize - Files.Max(f => f.Size);
}

public enum ScanOutcome { Completed, Cancelled, Failed }

public sealed class ScanResult
{
    public required IReadOnlyList<DuplicateGroup> Groups { get; init; }
    public required IReadOnlyList<SkippedItem> Skipped { get; init; }
    public required MatchProperties Properties { get; init; }
    public int FilesCompared { get; init; }
}

public enum ScanPhase { Listing, CheckingFiles, Hashing, Grouping, Done }

/// <summary>Written by the scanner, polled by the UI on a timer.</summary>
public sealed class ScanProgress
{
    private long _processed, _total, _found;
    private volatile string _current = "";
    private volatile int _phase;

    public ScanPhase Phase { get => (ScanPhase)_phase; set => _phase = (int)value; }
    public string CurrentPath { get => _current; set => _current = value; }
    public long FilesFound => Interlocked.Read(ref _found);
    public long Processed => Interlocked.Read(ref _processed);
    public long Total => Interlocked.Read(ref _total);
    /// <summary>True when Processed/Total are bytes (hashing) rather than file counts.</summary>
    public bool CountsBytes => Phase == ScanPhase.Hashing;

    internal void AddFound() => Interlocked.Increment(ref _found);
    internal void AddProcessed(long n) => Interlocked.Add(ref _processed, n);
    internal void StartPhase(ScanPhase p, long total)
    {
        Interlocked.Exchange(ref _processed, 0);
        Interlocked.Exchange(ref _total, total);
        Phase = p;
    }
}
