using System.Text;
using DupRemover.Core.Native;

namespace DupRemover.Core;

/// <summary>One group to merge: keep one file, delete the others.</summary>
public sealed record GroupPlan(FileRecord Keep, IReadOnlyList<FileRecord> Delete);

public sealed record PermanentItem(string Path, long Size, string Reason);

public sealed record DeletionSummary(int FileCount, long TotalBytes, int GroupsSkipped, IReadOnlyList<PermanentItem> Permanent);

public enum DeletionMethod { RecycleBin, Permanent }

public sealed record DeletedItem(string Path, DeletionMethod Method);

public sealed class DeletionReport
{
    public List<DeletedItem> Deleted { get; } = [];
    public List<SkippedItem> Skipped { get; } = [];
    public List<SkippedItem> Failed { get; } = [];
    public bool Cancelled { get; set; }
    public string LogPath { get; set; } = "";
}

public sealed class DeletionProgress
{
    private int _done;
    private volatile string _current = "";
    public int Total { get; internal set; }
    public int Done => Volatile.Read(ref _done);
    public string CurrentPath { get => _current; internal set => _current = value; }
    internal void Step() => Interlocked.Increment(ref _done);
}

public interface IFileRemover
{
    void Recycle(string path);
    void DeletePermanently(string path);
}

/// <summary>Recycle Bin via SHFileOperation (call from an STA thread); permanent delete via File.Delete.</summary>
public sealed class ShellFileRemover(IntPtr ownerWindow) : IFileRemover
{
    public void Recycle(string path)
    {
        var op = new NativeMethods.SHFILEOPSTRUCTW
        {
            hwnd = ownerWindow,
            wFunc = NativeMethods.FO_DELETE,
            pFrom = path + "\0",
            fFlags = (ushort)(NativeMethods.FOF_ALLOWUNDO | NativeMethods.FOF_NOCONFIRMATION | NativeMethods.FOF_SILENT
                              | NativeMethods.FOF_NOERRORUI | NativeMethods.FOF_WANTNUKEWARNING),
        };
        int rc = NativeMethods.SHFileOperationW(ref op);
        if (rc != 0) throw new IOException($"The Recycle Bin operation failed (code 0x{rc:X})");
        if (op.fAnyOperationsAborted) throw new IOException("Sending to the Recycle Bin was cancelled");
        if (File.Exists(path)) throw new IOException("The file is still there after sending it to the Recycle Bin");
    }

    public void DeletePermanently(string path) => File.Delete(path);
}

public static class AppFolder
{
    public static string Path => AppContext.BaseDirectory;

    /// <summary>Null if the app's folder is writable, else why not.</summary>
    public static string? CheckWritable(string? folder = null)
    {
        folder ??= Path;
        var probe = System.IO.Path.Combine(folder, $".write-test-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(probe, "test");
            File.Delete(probe);
            return null;
        }
        catch (Exception e) { return e.Message; }
    }
}

public sealed class SafeDeleter
{
    private readonly IFileRemover _remover;
    private readonly IRecycleBinPolicy _policy;
    private readonly FileHasher _hasher;

    public SafeDeleter(IFileRemover remover, IRecycleBinPolicy policy, FileHasher? hasher = null)
    {
        _remover = remover;
        _policy = policy;
        _hasher = hasher ?? DuplicateFinder.ComputeSha1;
    }

    public DeletionSummary Summarize(IReadOnlyList<GroupPlan> plans, int groupsSkipped)
    {
        var files = plans.SelectMany(p => p.Delete).ToList();
        var permanent = files
            .Select(f => (f, reason: _policy.GetPermanentReason(f.Path, f.Size)))
            .Where(x => x.reason != null)
            .Select(x => new PermanentItem(x.f.Path, x.f.Size, x.reason!))
            .ToList();
        return new DeletionSummary(files.Count, files.Sum(f => f.Size), groupsSkipped, permanent);
    }

    /// <param name="approvedPermanent">Paths the user explicitly confirmed for permanent deletion.</param>
    public DeletionReport Run(IReadOnlyList<GroupPlan> plans, MatchProperties props, ISet<string> approvedPermanent,
        string logPath, DeletionProgress progress, CancellationToken ct)
    {
        var report = new DeletionReport { LogPath = logPath };
        progress.Total = plans.Sum(p => p.Delete.Count);
        using var log = new StreamWriter(logPath, false, new UTF8Encoding(true)) { AutoFlush = true };
        log.WriteLine("Duplicate File Remover — merge log");
        log.WriteLine($"Started:    {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        log.WriteLine($"Properties: {props}");
        log.WriteLine($"Groups:     {plans.Count}, files to delete: {progress.Total}");
        log.WriteLine();

        try
        {
            foreach (var plan in plans)
            {
                string? groupFailure = null;
                foreach (var del in plan.Delete)
                {
                    ct.ThrowIfCancellationRequested();
                    progress.CurrentPath = del.Path;
                    try
                    {
                        if (groupFailure != null)
                        {
                            Skip(report, log, del.Path, groupFailure);
                            continue;
                        }

                        var (fail, keptFailed) = Verify(plan.Keep, del, props, ct);
                        if (fail != null)
                        {
                            if (keptFailed) groupFailure = fail;
                            Skip(report, log, del.Path, fail);
                            continue;
                        }

                        long size = new FileInfo(del.Path).Length;
                        var permanentReason = _policy.GetPermanentReason(del.Path, size);
                        if (permanentReason != null && !approvedPermanent.Contains(del.Path))
                        {
                            Skip(report, log, del.Path, $"Would be deleted permanently ({permanentReason}) and that wasn't confirmed");
                            continue;
                        }

                        var attr = File.GetAttributes(del.Path);
                        if ((attr & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(del.Path, attr & ~FileAttributes.ReadOnly);

                        if (permanentReason != null)
                        {
                            _remover.DeletePermanently(del.Path);
                            report.Deleted.Add(new DeletedItem(del.Path, DeletionMethod.Permanent));
                            log.WriteLine($"DELETED (permanent)     {del.Path}");
                        }
                        else
                        {
                            _remover.Recycle(del.Path);
                            report.Deleted.Add(new DeletedItem(del.Path, DeletionMethod.RecycleBin));
                            log.WriteLine($"DELETED (Recycle Bin)   {del.Path}");
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e)
                    {
                        report.Failed.Add(new SkippedItem(del.Path, e.Message));
                        log.WriteLine($"FAILED                  {del.Path}  —  {e.Message}");
                    }
                    finally { progress.Step(); }
                }
            }
        }
        catch (OperationCanceledException)
        {
            report.Cancelled = true;
        }

        log.WriteLine();
        log.WriteLine($"Finished:   {DateTime.Now:yyyy-MM-dd HH:mm:ss}{(report.Cancelled ? "  (cancelled by the user)" : "")}");
        log.WriteLine($"Deleted: {report.Deleted.Count}, skipped: {report.Skipped.Count}, failed: {report.Failed.Count}");
        return report;
    }

    private static void Skip(DeletionReport r, StreamWriter log, string path, string reason)
    {
        r.Skipped.Add(new SkippedItem(path, reason));
        log.WriteLine($"SKIPPED                 {path}  —  {reason}");
    }

    /// <summary>Re-checks both files right before deleting. Returns (failure reason, whether the kept file is the problem).</summary>
    internal (string? Failure, bool KeptFailed) Verify(FileRecord keep, FileRecord del, MatchProperties props, CancellationToken ct)
    {
        if (!File.Exists(keep.Path)) return ("Kept file no longer exists: " + keep.Path, true);
        if (!File.Exists(del.Path)) return ("File no longer exists", false);

        FileIdentity idK, idD;
        try { idK = FileProbe.GetIdentity(keep.Path); }
        catch (Exception e) { return ("Kept file can't be checked: " + e.Message, true); }
        try { idD = FileProbe.GetIdentity(del.Path); }
        catch (Exception e) { return ("File can't be checked: " + e.Message, false); }

        if (idK.VolumeSerial == idD.VolumeSerial && idK.FileIndex == idD.FileIndex)
            return ("Both paths now point to the same physical file", false);
        if (idD.LinkCount > 1) return ($"File now has {idD.LinkCount} hard links", false);
        if (idK.LinkCount > 1) return ($"Kept file now has {idK.LinkCount} hard links", true);
        if ((File.GetAttributes(del.Path) & FileAttributes.ReparsePoint) != 0 &&
            FileProbe.GetReparseKind(del.Path) is ReparseKind.SymbolicLink or ReparseKind.JunctionOrMountPoint)
            return ("File is now a symbolic link", false);

        var nameK = System.IO.Path.GetFileName(keep.Path);
        var nameD = System.IO.Path.GetFileName(del.Path);
        if (props.HasFlag(MatchProperties.Name) &&
            !System.IO.Path.GetFileNameWithoutExtension(nameK).Equals(System.IO.Path.GetFileNameWithoutExtension(nameD), StringComparison.OrdinalIgnoreCase))
            return ("File names no longer match", false);
        if (props.HasFlag(MatchProperties.Extension) &&
            !System.IO.Path.GetExtension(nameK).Equals(System.IO.Path.GetExtension(nameD), StringComparison.OrdinalIgnoreCase))
            return ("File extensions no longer match", false);

        if (props.HasFlag(MatchProperties.Size) || props.HasFlag(MatchProperties.Content))
        {
            long sK = new FileInfo(keep.Path).Length, sD = new FileInfo(del.Path).Length;
            if (sK != sD) return ($"Sizes no longer match ({sK:N0} vs {sD:N0} bytes)", false);
        }

        if (props.HasFlag(MatchProperties.Content))
        {
            string hK, hD;
            try { hK = _hasher(keep.Path, _ => { }, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { return ("Kept file: " + FileProbe.DescribeReadError(e), true); }
            try { hD = _hasher(del.Path, _ => { }, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { return (FileProbe.DescribeReadError(e), false); }
            if (!hK.Equals(hD, StringComparison.OrdinalIgnoreCase)) return ("SHA-1 no longer matches", false);
        }
        return (null, false);
    }

    public static string NewLogPath(string? folder = null) =>
        System.IO.Path.Combine(folder ?? AppFolder.Path, $"DupRemover_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");
}
