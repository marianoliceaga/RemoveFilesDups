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
    private readonly FileVerifier _verifier;

    public SafeDeleter(IFileRemover remover, IRecycleBinPolicy policy, FileHasher? hasher = null)
    {
        _remover = remover;
        _policy = policy;
        _verifier = new FileVerifier(hasher);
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

                        var (fail, keptFailed) = _verifier.Verify(plan.Keep.Path, del.Path, props, ct);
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

    public static string NewLogPath(string? folder = null) =>
        System.IO.Path.Combine(folder ?? AppFolder.Path, $"DupRemover_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");
}
