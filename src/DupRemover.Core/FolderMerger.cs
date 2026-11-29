using System.IO.Enumeration;
using System.Text;

namespace DupRemover.Core;

public enum MoveAction
{
    /// <summary>Nothing at the target path: move the file there.</summary>
    Move,
    /// <summary>A duplicate already sits at the target path: keep it, remove the origin copy.</summary>
    DeleteDuplicate,
    /// <summary>A different file (or a folder) is at the target path: leave the origin file where it is.</summary>
    Conflict,
    /// <summary>Not handled (link, unreadable folder, ...): left where it is.</summary>
    Skip,
}

public sealed record MoveItem(string Source, string Target, long Size, MoveAction Action, string? Reason);

public sealed class FolderMovePlan
{
    public required string Origin { get; init; }
    public required string Destination { get; init; }
    public required IReadOnlyList<MoveItem> Items { get; init; }
    public required IReadOnlyList<PermanentItem> Permanent { get; init; }

    public IEnumerable<MoveItem> Of(MoveAction a) => Items.Where(i => i.Action == a);
    public int Count(MoveAction a) => Items.Count(i => i.Action == a);
    public long Bytes(MoveAction a) => Items.Where(i => i.Action == a).Sum(i => i.Size);
}

public sealed record MovedItem(string Source, string Target);

public sealed class FolderMoveReport
{
    public List<MovedItem> Moved { get; } = [];
    public List<DeletedItem> DeletedDuplicates { get; } = [];
    public List<SkippedItem> Skipped { get; } = [];
    public List<SkippedItem> Failed { get; } = [];
    public List<string> RemovedFolders { get; } = [];
    public bool OriginRemoved { get; set; }
    public bool Cancelled { get; set; }
    public string LogPath { get; set; } = "";
}

/// <summary>
/// Moves every file of an origin folder to the same relative path under a destination folder,
/// then removes the origin's folders that end up empty. A file already present at the target
/// that is a duplicate (per the scan's checked properties) is kept and the origin copy is removed;
/// a different file at the target is a conflict and the origin file stays.
/// </summary>
public sealed class FolderMerger
{
    private readonly IFileRemover _remover;
    private readonly IRecycleBinPolicy _policy;
    private readonly FileHasher _hasher;
    private readonly FileVerifier _verifier;

    public FolderMerger(IFileRemover remover, IRecycleBinPolicy policy, FileHasher? hasher = null)
    {
        _remover = remover;
        _policy = policy;
        _hasher = hasher ?? DuplicateFinder.ComputeSha1;
        _verifier = new FileVerifier(_hasher);
    }

    /// <summary>Null if the pair is usable; otherwise why not.</summary>
    public static string? Validate(string origin, string destination)
    {
        if (string.IsNullOrWhiteSpace(origin)) return "Choose the origin folder.";
        if (string.IsNullOrWhiteSpace(destination)) return "Choose the destination folder.";
        string o, d;
        try { o = PathUtil.Normalize(origin); d = PathUtil.Normalize(destination); }
        catch (Exception e) { return "Invalid path: " + e.Message; }
        if (!Directory.Exists(o)) return "The origin folder doesn't exist.";
        if (!Directory.Exists(d)) return "The destination folder doesn't exist.";
        if (o.Equals(d, StringComparison.OrdinalIgnoreCase)) return "Origin and destination are the same folder.";
        if (PathUtil.IsSameOrUnder(d, o)) return "The destination is inside the origin folder.";
        if (Path.GetPathRoot(o)!.Equals(o, StringComparison.OrdinalIgnoreCase)) return "The origin can't be a drive root.";
        return null;
    }

    public FolderMovePlan Analyze(string origin, string destination, MatchProperties props, DeletionProgress progress, CancellationToken ct)
    {
        var o = PathUtil.Normalize(origin);
        var d = PathUtil.Normalize(destination);
        var error = Validate(o, d);
        if (error != null) throw new InvalidOperationException(error);

        bool crossVolume = !SameVolume(o, d);
        var items = new List<MoveItem>();
        var opts = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0 };
        var stack = new Stack<string>();
        stack.Push(o);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            progress.CurrentPath = dir;
            List<(string Path, FileAttributes Attr, long Len, bool IsDir)> entries;
            try
            {
                entries = new FileSystemEnumerable<(string, FileAttributes, long, bool)>(dir,
                    (ref FileSystemEntry e) => (e.ToFullPath(), e.Attributes, e.Length, e.IsDirectory), opts).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                items.Add(new MoveItem(dir, "", 0, MoveAction.Skip, "Folder can't be read; left in place: " + e.Message));
                continue;
            }

            var subdirs = new List<string>();
            foreach (var (path, attr, len, isDir) in entries)
            {
                bool isLink = (attr & FileAttributes.ReparsePoint) != 0 &&
                              FileProbe.GetReparseKind(path) is ReparseKind.SymbolicLink or ReparseKind.JunctionOrMountPoint;
                if (isDir)
                {
                    if (isLink) items.Add(new MoveItem(path, "", 0, MoveAction.Skip, "Link or junction (not followed); left in place"));
                    else subdirs.Add(path);
                    continue;
                }

                var target = Path.Combine(d, Path.GetRelativePath(o, path));
                if (isLink) { items.Add(new MoveItem(path, target, len, MoveAction.Skip, "Symbolic link; left in place")); continue; }
                if (PathUtil.IsSameOrUnder(target, o))
                {
                    items.Add(new MoveItem(path, target, len, MoveAction.Skip, "Its new path would be inside the origin folder"));
                    continue;
                }
                if (crossVolume && FileProbe.IsCloudOnly(attr))
                {
                    items.Add(new MoveItem(path, target, len, MoveAction.Skip, "Cloud-only file (moving it to another drive would download it)"));
                    continue;
                }
                items.Add(Classify(path, target, len, props, ct));
                progress.Step();
            }
            subdirs.Sort(PathUtil.Comparer);
            for (int i = subdirs.Count - 1; i >= 0; i--) stack.Push(subdirs[i]);
        }

        var permanent = items.Where(i => i.Action == MoveAction.DeleteDuplicate)
            .Select(i => (i, reason: _policy.GetPermanentReason(i.Source, i.Size)))
            .Where(x => x.reason != null)
            .Select(x => new PermanentItem(x.i.Source, x.i.Size, x.reason!))
            .ToList();
        return new FolderMovePlan { Origin = o, Destination = d, Items = items, Permanent = permanent };
    }

    private MoveItem Classify(string source, string target, long size, MatchProperties props, CancellationToken ct)
    {
        if (Directory.Exists(target))
            return new MoveItem(source, target, size, MoveAction.Conflict, "A folder with this name already exists at the destination");
        if (!File.Exists(target))
            return new MoveItem(source, target, size, MoveAction.Move, null);
        var (fail, _) = _verifier.Verify(target, source, props, ct);
        return fail == null
            ? new MoveItem(source, target, size, MoveAction.DeleteDuplicate, null)
            : new MoveItem(source, target, size, MoveAction.Conflict, "A different file already exists at the destination (" + fail + ")");
    }

    /// <param name="approvedPermanent">Origin duplicates the user confirmed for permanent deletion.</param>
    public FolderMoveReport Execute(FolderMovePlan plan, MatchProperties props, ISet<string> approvedPermanent,
        string logPath, DeletionProgress progress, CancellationToken ct)
    {
        var report = new FolderMoveReport { LogPath = logPath };
        progress.Total = plan.Items.Count;
        using var log = new StreamWriter(logPath, false, new UTF8Encoding(true)) { AutoFlush = true };
        log.WriteLine("Duplicate File Remover — folder move log");
        log.WriteLine($"Started:     {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        log.WriteLine($"Origin:      {plan.Origin}");
        log.WriteLine($"Destination: {plan.Destination}");
        log.WriteLine($"Duplicates judged by: {props}");
        log.WriteLine($"To move: {plan.Count(MoveAction.Move)}, duplicates to delete: {plan.Count(MoveAction.DeleteDuplicate)}, " +
                      $"conflicts: {plan.Count(MoveAction.Conflict)}, other skips: {plan.Count(MoveAction.Skip)}");
        log.WriteLine();

        void Skip(string path, string reason)
        {
            report.Skipped.Add(new SkippedItem(path, reason));
            log.WriteLine($"SKIPPED                 {path}  —  {reason}");
        }

        try
        {
            foreach (var item in plan.Items)
            {
                ct.ThrowIfCancellationRequested();
                progress.CurrentPath = item.Source;
                try
                {
                    switch (item.Action)
                    {
                        case MoveAction.Skip:
                        case MoveAction.Conflict:
                            Skip(item.Source, item.Reason ?? "");
                            break;

                        case MoveAction.Move:
                            if (!File.Exists(item.Source)) { Skip(item.Source, "File no longer exists"); break; }
                            if (File.Exists(item.Target) || Directory.Exists(item.Target))
                            {
                                Skip(item.Source, "Something now exists at the destination path: " + item.Target);
                                break;
                            }
                            Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
                            if (SameVolume(item.Source, item.Target)) File.Move(item.Source, item.Target, overwrite: false);
                            else CopyVerifyDelete(item.Source, item.Target, ct);
                            report.Moved.Add(new MovedItem(item.Source, item.Target));
                            log.WriteLine($"MOVED                   {item.Source}  ->  {item.Target}");
                            break;

                        case MoveAction.DeleteDuplicate:
                            var (fail, _) = _verifier.Verify(item.Target, item.Source, props, ct);
                            if (fail != null) { Skip(item.Source, "Re-check failed: " + fail); break; }
                            var permanentReason = _policy.GetPermanentReason(item.Source, new FileInfo(item.Source).Length);
                            if (permanentReason != null && !approvedPermanent.Contains(item.Source))
                            {
                                Skip(item.Source, $"Would be deleted permanently ({permanentReason}) and that wasn't confirmed");
                                break;
                            }
                            ClearReadOnly(item.Source);
                            if (permanentReason != null) _remover.DeletePermanently(item.Source);
                            else _remover.Recycle(item.Source);
                            var method = permanentReason != null ? DeletionMethod.Permanent : DeletionMethod.RecycleBin;
                            report.DeletedDuplicates.Add(new DeletedItem(item.Source, method));
                            log.WriteLine($"DELETED ({(method == DeletionMethod.Permanent ? "permanent" : "Recycle Bin")}){(method == DeletionMethod.Permanent ? "     " : "   ")}{item.Source}  (duplicate of {item.Target})");
                            break;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    report.Failed.Add(new SkippedItem(item.Source, e.Message));
                    log.WriteLine($"FAILED                  {item.Source}  —  {e.Message}");
                }
                finally { progress.Step(); }
            }
        }
        catch (OperationCanceledException) { report.Cancelled = true; }

        RemoveEmptyFolders(plan.Origin, report, log);

        log.WriteLine();
        log.WriteLine($"Finished:    {DateTime.Now:yyyy-MM-dd HH:mm:ss}{(report.Cancelled ? "  (cancelled by the user)" : "")}");
        log.WriteLine($"Moved: {report.Moved.Count}, duplicates deleted: {report.DeletedDuplicates.Count}, skipped: {report.Skipped.Count}, " +
                      $"failed: {report.Failed.Count}, folders removed: {report.RemovedFolders.Count}" +
                      (report.OriginRemoved ? "" : "  (origin folder kept: not empty)"));
        return report;
    }

    /// <summary>Across drives: copy to a temp name, check the copy's SHA-1, rename into place, then delete the source.</summary>
    private void CopyVerifyDelete(string source, string target, CancellationToken ct)
    {
        var tmp = target + ".dupremover-tmp";
        File.Copy(source, tmp, overwrite: false);
        try
        {
            var hs = _hasher(source, _ => { }, ct);
            var ht = _hasher(tmp, _ => { }, ct);
            if (!hs.Equals(ht, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The copy on the destination drive doesn't match the original (SHA-1 differs)");
            File.Move(tmp, target, overwrite: false);
        }
        catch
        {
            try { ClearReadOnly(tmp); File.Delete(tmp); } catch { }
            throw;
        }
        try { File.SetCreationTimeUtc(target, File.GetCreationTimeUtc(source)); } catch { }
        ClearReadOnly(source);
        File.Delete(source);   // its verified copy is in place, so this isn't data loss
    }

    private static void RemoveEmptyFolders(string origin, FolderMoveReport report, StreamWriter log)
    {
        var dirs = new List<string>();
        void Collect(string dir)
        {
            IEnumerable<string> subs;
            try { subs = Directory.EnumerateDirectories(dir).ToList(); } catch { return; }
            foreach (var s in subs)
            {
                if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0) continue;   // links stay
                Collect(s);
                dirs.Add(s);
            }
        }
        Collect(origin);
        dirs.Add(origin);   // deepest first, origin last
        foreach (var dir in dirs)
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(dir).Any()) continue;
                var attr = File.GetAttributes(dir);
                if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(dir, attr & ~FileAttributes.ReadOnly);
                Directory.Delete(dir);
                report.RemovedFolders.Add(dir);
                log.WriteLine($"REMOVED FOLDER          {dir}");
                if (dir.Equals(origin, StringComparison.OrdinalIgnoreCase)) report.OriginRemoved = true;
            }
            catch (Exception e)
            {
                log.WriteLine($"FOLDER KEPT             {dir}  —  {e.Message}");
            }
        }
    }

    private static void ClearReadOnly(string path)
    {
        var a = File.GetAttributes(path);
        if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, a & ~FileAttributes.ReadOnly);
    }

    private static bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(a), Path.GetPathRoot(b), StringComparison.OrdinalIgnoreCase);
}
