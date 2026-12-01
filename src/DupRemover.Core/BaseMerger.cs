using System.IO.Enumeration;
using System.Text;

namespace DupRemover.Core;

public enum BaseAction
{
    /// <summary>The same content (SHA-1) is already somewhere in BASE: delete this copy.</summary>
    DeleteRedundant,
    /// <summary>Not in BASE yet: move it to the same relative path inside BASE (renamed "name (2).ext" if that path is taken).</summary>
    MoveIn,
    /// <summary>Left where it is (link, cloud-only, unreadable, skipped group); its folder is kept.</summary>
    Skip,
}

/// <param name="Target">DeleteRedundant: the BASE copy that stays. MoveIn: where the file goes inside BASE.</param>
public sealed record BaseItem(string Source, string Target, long Size, BaseAction Action, LocText? Reason, bool Renamed = false);

public sealed class BaseMergePlan
{
    public required string Base { get; init; }
    public required IReadOnlyList<string> Folders { get; init; }
    public required IReadOnlyList<BaseItem> Items { get; init; }
    public required IReadOnlyList<PermanentItem> Permanent { get; init; }

    public int Count(BaseAction a) => Items.Count(i => i.Action == a);
    public long Bytes(BaseAction a) => Items.Where(i => i.Action == a).Sum(i => i.Size);
    public int RenamedCount => Items.Count(i => i.Action == BaseAction.MoveIn && i.Renamed);
}

public sealed record MovedItem(string Source, string Target);

public sealed class BaseMergeReport
{
    public List<MovedItem> Moved { get; } = [];
    public List<DeletedItem> Deleted { get; } = [];
    public List<SkippedItem> Skipped { get; } = [];
    public List<SkippedItem> Failed { get; } = [];
    public List<string> RemovedFolders { get; } = [];
    /// <summary>Other folders that still exist after the merge, and why.</summary>
    public List<SkippedItem> KeptFolders { get; } = [];
    public bool Cancelled { get; set; }
    public string LogPath { get; set; } = "";
}

/// <summary>
/// Makes BASE the single source of truth: every file in the merged folders is either already in BASE
/// (same SHA-1, anywhere in BASE outside the merged folders) and deleted, or moved into BASE at the same
/// relative path. Merged folders may lie outside BASE or inside it (e.g. BASE\Music); they are removed once
/// empty. Nothing outside the merged folders is ever deleted or overwritten.
/// </summary>
public sealed class BaseMerger
{
    private readonly IFileRemover _remover;
    private readonly IRecycleBinPolicy _policy;
    private readonly FileHasher _hasher;
    private readonly FileVerifier _verifier;
    private const MatchProperties ContentCheck = MatchProperties.Size | MatchProperties.Content;

    public BaseMerger(IFileRemover remover, IRecycleBinPolicy policy, FileHasher? hasher = null)
    {
        _remover = remover;
        _policy = policy;
        _hasher = hasher ?? DuplicateFinder.ComputeSha1;
        _verifier = new FileVerifier(_hasher);
    }

    // ------------------------------------------------------------------ validation / suggestions

    public static string? ValidateBase(string? basePath)
    {
        if (string.IsNullOrWhiteSpace(basePath)) return Loc.T("Base.Choose");
        try { basePath = PathUtil.Normalize(basePath); } catch (Exception e) { return Loc.F("Path.Invalid", e.Message); }
        return Directory.Exists(basePath) ? null : Loc.T("Base.Missing");
    }

    /// <summary>Null if <paramref name="folder"/> may be merged into BASE and then deleted.</summary>
    public static string? ValidateFolder(string basePath, string folder)
    {
        string b, f;
        try { b = PathUtil.Normalize(basePath); f = PathUtil.Normalize(folder); }
        catch (Exception e) { return Loc.F("Path.Invalid", e.Message); }
        if (!Directory.Exists(f)) return Loc.T("Folder.Missing");
        if (Path.GetPathRoot(f)!.Equals(f, StringComparison.OrdinalIgnoreCase)) return Loc.T("Folder.DriveRoot");
        if (f.Equals(b, StringComparison.OrdinalIgnoreCase)) return Loc.T("Folder.IsBase");
        if (PathUtil.IsSameOrUnder(b, f)) return Loc.T("Folder.ContainsBase");
        return null;   // outside BASE, or a subfolder of BASE (its files are folded into BASE)
    }

    /// <summary>Deduplicates and drops folders that lie inside another folder of the list.</summary>
    public static List<string> Collapse(IEnumerable<string> folders)
    {
        var list = folders.Select(PathUtil.Normalize).Distinct(PathUtil.Comparer).OrderBy(f => f.Length).ToList();
        var result = new List<string>();
        foreach (var f in list)
            if (!result.Any(r => PathUtil.IsSameOrUnder(f, r))) result.Add(f);
        return result.OrderBy(f => f, PathUtil.Comparer).ToList();
    }

    /// <summary>
    /// Folders holding at least one duplicate of a BASE file: the parent folders of the copies outside BASE.
    /// Folders inside BASE are never suggested; they can only be added by hand.
    /// </summary>
    public static List<string> SuggestFolders(string basePath, IEnumerable<IReadOnlyList<string>> groups)
    {
        var b = PathUtil.Normalize(basePath);
        var parents = new List<string>();
        foreach (var g in groups)
        {
            if (!g.Any(p => PathUtil.IsSameOrUnder(p, b))) continue;
            foreach (var p in g.Where(p => !PathUtil.IsSameOrUnder(p, b)))
            {
                var parent = Path.GetDirectoryName(p);
                if (parent != null && ValidateFolder(b, parent) == null) parents.Add(parent);
            }
        }
        return Collapse(parents);
    }

    // ------------------------------------------------------------------ analysis

    /// <param name="skippedFiles">Files in groups the user chose to skip: left where they are.</param>
    public BaseMergePlan Analyze(string basePath, IReadOnlyList<string> folders, ISet<string> skippedFiles,
        DeletionProgress progress, CancellationToken ct)
    {
        var b = PathUtil.Normalize(basePath);
        if (ValidateBase(b) is string be) throw new InvalidOperationException(be);
        var others = Collapse(folders);
        foreach (var f in others)
            if (ValidateFolder(b, f) is string fe) throw new InvalidOperationException($"{f}: {fe}");

        // Index BASE by size, leaving out the merged folders that lie inside BASE (they are not "BASE":
        // a file there must never match itself or another copy that is about to go).
        // Hash BASE files only when an outside file has the same size.
        var merged = new HashSet<string>(others, PathUtil.Comparer);
        var baseBySize = new Dictionary<long, List<string>>();
        foreach (var (path, _, len, isDir, isLink) in Walk(b, progress, ct, null, skipDirs: merged))
        {
            if (isDir || isLink) continue;
            if (!baseBySize.TryGetValue(len, out var l)) baseBySize[len] = l = [];
            l.Add(path);
        }
        var hashCache = new Dictionary<string, string?>(PathUtil.Comparer);
        string? HashOf(string p)
        {
            if (hashCache.TryGetValue(p, out var h)) return h;
            try { h = _hasher(p, _ => { }, ct); }
            catch (OperationCanceledException) { throw; }
            catch { h = null; }
            return hashCache[p] = h;
        }

        // Content and paths already claimed by files planned to move in (so two identical outside files don't both move in).
        var plannedContent = new Dictionary<(long, string), string>();
        var plannedTargets = new HashSet<string>(PathUtil.Comparer);
        var items = new List<BaseItem>();

        foreach (var folder in others)
        {
            foreach (var (path, attr, len, isDir, isLink) in Walk(folder, progress, ct, items))
            {
                if (isLink) { items.Add(new BaseItem(path, "", 0, BaseAction.Skip, Loc.Text("Plan.Link"))); continue; }
                if (isDir) continue;
                progress.CurrentPath = path;
                progress.Step();

                if (skippedFiles.Contains(path)) { items.Add(new BaseItem(path, "", len, BaseAction.Skip, Loc.Text("Plan.SkippedGroup"))); continue; }
                if (FileProbe.IsCloudOnly(attr)) { items.Add(new BaseItem(path, "", len, BaseAction.Skip, Loc.Text("Skip.CloudOnly"))); continue; }

                string hash;
                try { hash = _hasher(path, _ => { }, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { items.Add(new BaseItem(path, "", len, BaseAction.Skip, FileProbe.DescribeReadError(e))); continue; }

                string? inBase = null;
                if (baseBySize.TryGetValue(len, out var candidates))
                    inBase = candidates.FirstOrDefault(c => HashOf(c) == hash);
                if (inBase == null && plannedContent.TryGetValue((len, hash), out var planned)) inBase = planned;
                if (inBase != null)
                {
                    items.Add(new BaseItem(path, inBase, len, BaseAction.DeleteRedundant, null));
                    continue;
                }

                var target = TargetInBase(b, folder, path, others);
                bool renamed = false;
                if (File.Exists(target) || Directory.Exists(target) || plannedTargets.Contains(target))
                {
                    target = FreeName(target, plannedTargets);
                    renamed = true;
                }
                plannedTargets.Add(target);
                plannedContent[(len, hash)] = target;
                items.Add(new BaseItem(path, target, len, BaseAction.MoveIn,
                    renamed ? Loc.Text("Plan.Renamed") : null, renamed));
            }
        }

        var permanent = items.Where(i => i.Action == BaseAction.DeleteRedundant)
            .Select(i => (i, reason: _policy.GetPermanentReason(i.Source, i.Size)))
            .Where(x => x.reason != null)
            .Select(x => new PermanentItem(x.i.Source, x.i.Size, x.reason!))
            .ToList();
        return new BaseMergePlan { Base = b, Folders = others, Items = items, Permanent = permanent };
    }

    /// <summary>
    /// Where a file goes inside BASE: the same path relative to its merged folder. If that lands inside a
    /// merged folder (e.g. BASE\Music\music\x with merged folder BASE\Music → BASE\music\x, which on Windows is
    /// BASE\Music\x), leading levels are dropped until it doesn't: BASE\x.
    /// </summary>
    public static string TargetInBase(string basePath, string folder, string file, IReadOnlyCollection<string> mergedFolders)
    {
        var parts = Path.GetRelativePath(folder, file).Split(Path.DirectorySeparatorChar);
        for (int skip = 0; skip < parts.Length; skip++)
        {
            var target = Path.Combine([basePath, .. parts[skip..]]);
            if (!mergedFolders.Any(m => PathUtil.IsSameOrUnder(target, m))) return target;
        }
        return Path.Combine(basePath, parts[^1]);
    }

    /// <summary>Recursive listing that never follows symbolic links or junctions (it reports them as links).</summary>
    private static IEnumerable<(string Path, FileAttributes Attr, long Len, bool IsDir, bool IsLink)> Walk(
        string root, DeletionProgress progress, CancellationToken ct, List<BaseItem>? errors, ISet<string>? skipDirs = null)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0 };
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            progress.CurrentPath = dir;
            List<(string, FileAttributes, long, bool)> entries;
            try
            {
                entries = new FileSystemEnumerable<(string, FileAttributes, long, bool)>(dir,
                    (ref FileSystemEntry e) => (e.ToFullPath(), e.Attributes, e.Length, e.IsDirectory), opts).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors?.Add(new BaseItem(dir, "", 0, BaseAction.Skip, Loc.Text("Plan.FolderUnreadable", e.Message)));
                continue;
            }
            var subdirs = new List<string>();
            foreach (var (path, attr, len, isDir) in entries)
            {
                bool isLink = (attr & FileAttributes.ReparsePoint) != 0 &&
                              FileProbe.GetReparseKind(path) is ReparseKind.SymbolicLink or ReparseKind.JunctionOrMountPoint;
                if (isDir && skipDirs != null && skipDirs.Contains(path)) continue;
                yield return (path, attr, len, isDir, isLink);
                if (isDir && !isLink) subdirs.Add(path);
            }
            subdirs.Sort(PathUtil.Comparer);
            for (int i = subdirs.Count - 1; i >= 0; i--) stack.Push(subdirs[i]);
        }
    }

    /// <summary>"name (2).ext", "name (3).ext", ... — the first one not on disk and not already planned.</summary>
    public static string FreeName(string path, ISet<string>? taken = null)
    {
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int n = 2; ; n++)
        {
            var candidate = Path.Combine(dir, $"{name} ({n}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate) && (taken == null || !taken.Contains(candidate)))
                return candidate;
        }
    }

    // ------------------------------------------------------------------ execution

    /// <param name="approvedPermanent">Redundant copies the user confirmed for permanent deletion.</param>
    public BaseMergeReport Execute(BaseMergePlan plan, ISet<string> approvedPermanent, string logPath,
        DeletionProgress progress, CancellationToken ct)
    {
        var report = new BaseMergeReport { LogPath = logPath };
        progress.Total = plan.Items.Count;
        // The log is written in the UI language (labels padded so paths line up).
        static string Tag(string key) => Loc.T(key).PadRight(24);
        static string Now() => DateTime.Now.ToString("G", Loc.Culture);
        using var log = new StreamWriter(logPath, false, new UTF8Encoding(true)) { AutoFlush = true };
        log.WriteLine(Loc.T("Log.Title"));
        log.WriteLine(Loc.F("Log.Started", Now()));
        log.WriteLine(Loc.F("Log.Base", plan.Base));
        foreach (var f in plan.Folders) log.WriteLine(Loc.F("Log.Folder", f));
        log.WriteLine(Loc.F("Log.Plan", plan.Count(BaseAction.DeleteRedundant), plan.Count(BaseAction.MoveIn),
                            plan.RenamedCount, plan.Count(BaseAction.Skip)));
        log.WriteLine();

        void Skip(string path, LocText reason)
        {
            report.Skipped.Add(new SkippedItem(path, reason));
            log.WriteLine($"{Tag("Log.Skipped")}{path}  —  {reason}");
        }

        void DeleteRedundant(string source, string keptInBase)
        {
            var (fail, _) = _verifier.Verify(keptInBase, source, ContentCheck, ct);
            if (fail != null) { Skip(source, Loc.Text("Merge.RecheckFailed", fail)); return; }
            var permanentReason = _policy.GetPermanentReason(source, new FileInfo(source).Length);
            if (permanentReason != null && !approvedPermanent.Contains(source))
            {
                Skip(source, Loc.Text("Merge.PermanentNotConfirmed", permanentReason));
                return;
            }
            FileOps.ClearReadOnly(source);
            if (permanentReason != null) _remover.DeletePermanently(source); else _remover.Recycle(source);
            var method = permanentReason != null ? DeletionMethod.Permanent : DeletionMethod.RecycleBin;
            report.Deleted.Add(new DeletedItem(source, method));
            log.WriteLine($"{Tag(method == DeletionMethod.Permanent ? "Log.DeletedPermanent" : "Log.DeletedBin")}{source}  {Loc.F("Log.AlreadyIn", keptInBase)}");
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
                        case BaseAction.Skip:
                            Skip(item.Source, item.Reason ?? LocText.Raw(""));
                            break;

                        case BaseAction.DeleteRedundant:
                            if (!File.Exists(item.Source)) { Skip(item.Source, Loc.Text("Verify.Gone")); break; }
                            DeleteRedundant(item.Source, item.Target);
                            break;

                        case BaseAction.MoveIn:
                            if (!File.Exists(item.Source)) { Skip(item.Source, Loc.Text("Verify.Gone")); break; }
                            var target = item.Target;
                            bool renamed = item.Renamed;
                            if (File.Exists(target))
                            {
                                // Something arrived at the target since the analysis: same content → it's already in BASE.
                                if (_verifier.Verify(target, item.Source, ContentCheck, ct).Failure == null)
                                {
                                    DeleteRedundant(item.Source, target);
                                    break;
                                }
                                target = FreeName(target);
                                renamed = true;
                            }
                            else if (Directory.Exists(target)) { target = FreeName(target); renamed = true; }
                            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                            FileOps.Move(item.Source, target, _hasher, ct);
                            report.Moved.Add(new MovedItem(item.Source, target));
                            log.WriteLine($"{Tag("Log.Moved")}{item.Source}  ->  {target}{(renamed ? "  " + Loc.T("Log.RenamedNote") : "")}");
                            break;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    report.Failed.Add(new SkippedItem(item.Source, LocText.Raw(e.Message)));
                    log.WriteLine($"{Tag("Log.Failed")}{item.Source}  —  {e.Message}");
                }
                finally { progress.Step(); }
            }
        }
        catch (OperationCanceledException) { report.Cancelled = true; }

        foreach (var folder in plan.Folders)
        {
            report.RemovedFolders.AddRange(FileOps.RemoveEmptyFolders(folder, log));
            if (Directory.Exists(folder))
            {
                int left = 0;
                try { left = Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Count(); } catch { }
                var why = Loc.Text("Merge.NotEmpty", left);
                report.KeptFolders.Add(new SkippedItem(folder, why));
                log.WriteLine($"{Tag("Log.FolderKept")}{folder}  —  {why}");
            }
        }

        log.WriteLine();
        log.WriteLine(Loc.F("Log.Finished", Now()) + (report.Cancelled ? "  " + Loc.T("Log.CancelledNote") : ""));
        log.WriteLine(Loc.F("Log.Totals", report.Moved.Count, report.Deleted.Count, report.Skipped.Count,
                            report.Failed.Count, report.RemovedFolders.Count, report.KeptFolders.Count));
        return report;
    }
}

internal static class FileOps
{
    public static void ClearReadOnly(string path)
    {
        var a = File.GetAttributes(path);
        if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, a & ~FileAttributes.ReadOnly);
    }

    public static bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(a), Path.GetPathRoot(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Same drive: rename. Other drive: copy to a temp name, check the copy's SHA-1, rename into place, delete the source.</summary>
    public static void Move(string source, string target, FileHasher hasher, CancellationToken ct)
    {
        if (SameVolume(source, target)) { File.Move(source, target, overwrite: false); return; }
        var tmp = target + ".dupremover-tmp";
        File.Copy(source, tmp, overwrite: false);
        try
        {
            if (!hasher(source, _ => { }, ct).Equals(hasher(tmp, _ => { }, ct), StringComparison.OrdinalIgnoreCase))
                throw new IOException(Loc.T("Move.CopyMismatch"));
            File.Move(tmp, target, overwrite: false);
        }
        catch
        {
            try { ClearReadOnly(tmp); File.Delete(tmp); } catch { }
            throw;
        }
        try { File.SetCreationTimeUtc(target, File.GetCreationTimeUtc(source)); } catch { }
        ClearReadOnly(source);
        File.Delete(source);   // its verified copy is in place
    }

    /// <summary>Removes empty folders below and including <paramref name="root"/>, deepest first. Links are never entered.</summary>
    public static List<string> RemoveEmptyFolders(string root, StreamWriter log)
    {
        var removed = new List<string>();
        var dirs = new List<string>();
        void Collect(string dir)
        {
            List<string> subs;
            try { subs = Directory.EnumerateDirectories(dir).ToList(); } catch { return; }
            foreach (var s in subs)
            {
                if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0) continue;
                Collect(s);
                dirs.Add(s);
            }
        }
        if (!Directory.Exists(root)) return removed;
        Collect(root);
        dirs.Add(root);
        foreach (var dir in dirs)
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(dir).Any()) continue;
                var attr = File.GetAttributes(dir);
                if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(dir, attr & ~FileAttributes.ReadOnly);
                Directory.Delete(dir);
                removed.Add(dir);
                log.WriteLine(Loc.T("Log.FolderRemoved").PadRight(24) + dir);
            }
            catch (Exception e) { log.WriteLine(Loc.T("Log.FolderKept").PadRight(24) + $"{dir}  —  {e.Message}"); }
        }
        return removed;
    }
}
