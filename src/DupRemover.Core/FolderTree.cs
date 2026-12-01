using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;

namespace DupRemover.Core;

public enum CheckState { Unchecked, Checked, Indeterminate }

/// <summary>A scan source: a root folder plus the subfolders the user unchecked inside it.</summary>
public sealed record SourceDefinition(string Root, IReadOnlyList<string> Exclusions);

public sealed record ChildFolder(string Path, string Name);

/// <summary>
/// Tri-state folder tree. Rules (agreed with the user):
/// - Checking a node with no source above it makes it a source; nested sources are kept.
/// - Re-checking a node inside a source only restores it (no new source).
/// - Unchecking a node clears its subtree, including nested sources.
/// - A parent whose children are all checked shows Checked but does not become a source.
/// </summary>
public sealed class FolderTree
{
    private readonly Func<string, IReadOnlyList<ChildFolder>> _childLoader;

    /// <summary>Hook so the UI can defer the self-notification of a toggled checkbox (TwoWay binding re-entrancy).</summary>
    public Action<Action> Post { get; set; } = a => a();

    public ObservableCollection<FolderNode> Roots { get; } = [];

    /// <summary>Raised whenever the set of sources or exclusions may have changed.</summary>
    public event EventHandler? SelectionChanged;

    public FolderTree(Func<string, IReadOnlyList<ChildFolder>>? childLoader = null)
    {
        _childLoader = childLoader ?? FolderLister.ListSubfolders;
    }

    internal IReadOnlyList<ChildFolder> LoadChildren(string path) => _childLoader(path);

    public FolderNode AddRoot(RootEntry entry)
    {
        var n = new FolderNode(this, null, entry.Path, entry.DisplayName, entry.Kind);
        Roots.Add(n);
        return n;
    }

    /// <summary>Replaces the drive roots (keeps special folders first) after drives are plugged in or removed.</summary>
    public bool SyncDrives(IReadOnlyList<RootEntry> drives)
    {
        bool changed = false, hadSource = false;
        var wanted = drives.ToDictionary(d => d.Path + "|" + d.Kind, StringComparer.OrdinalIgnoreCase);
        foreach (var r in Roots.Where(r => r.Kind is NodeKind.FixedDrive or NodeKind.RemovableDrive).ToList())
        {
            if (!wanted.ContainsKey(r.FullPath + "|" + r.Kind))
            {
                hadSource |= r.State != CheckState.Unchecked;
                Roots.Remove(r);
                changed = true;
            }
        }
        int specialCount = Roots.Count(r => r.Kind == NodeKind.SpecialFolder);
        for (int i = 0; i < drives.Count; i++)
        {
            var d = drives[i];
            var existing = Roots.FirstOrDefault(r => r.Kind == d.Kind && r.FullPath.Equals(d.Path, StringComparison.OrdinalIgnoreCase));
            int target = specialCount + i;
            if (existing == null)
            {
                Roots.Insert(Math.Min(target, Roots.Count), new FolderNode(this, null, d.Path, d.DisplayName, d.Kind));
                changed = true;
            }
            else
            {
                int cur = Roots.IndexOf(existing);
                if (cur != target && target < Roots.Count) { Roots.Move(cur, target); changed = true; }
            }
        }
        if (hadSource) RaiseChanged();
        return changed;
    }

    /// <summary>Renames the top-level nodes (special folders, drives) after a language change; checks are kept.</summary>
    public void RefreshRootNames(IEnumerable<RootEntry> entries)
    {
        foreach (var e in entries)
        {
            var node = Roots.FirstOrDefault(r => r.Kind == e.Kind && r.FullPath.Equals(e.Path, StringComparison.OrdinalIgnoreCase));
            if (node != null) node.Name = e.DisplayName;
        }
    }

    /// <summary>True while <see cref="Toggle"/> is updating states (binding write-backs are ignored then).</summary>
    public bool IsToggling { get; private set; }

    /// <summary>The user clicked a checkbox.</summary>
    public void Toggle(FolderNode node)
    {
        if (IsToggling) return;
        IsToggling = true;
        try
        {
            if (node.State != CheckState.Checked)
            {
                bool insideSource = Ancestors(node).Any(a => a.IsSource);
                if (!insideSource) node.IsSource = true;
                SetSubtree(node, CheckState.Checked, clearSources: false);
            }
            else
            {
                SetSubtree(node, CheckState.Unchecked, clearSources: true);
            }
            UpdateAncestors(node);
        }
        finally { IsToggling = false; }
        RaiseChanged();
    }

    private static IEnumerable<FolderNode> Ancestors(FolderNode n)
    {
        for (var p = n.Parent; p != null; p = p.Parent) yield return p;
    }

    private static void SetSubtree(FolderNode n, CheckState s, bool clearSources)
    {
        n.State = s;
        if (clearSources) n.IsSource = false;
        foreach (var c in n.Children) SetSubtree(c, s, clearSources);
    }

    private static void UpdateAncestors(FolderNode n)
    {
        for (var p = n.Parent; p != null; p = p.Parent)
        {
            bool allChecked = p.Children.All(c => c.State == CheckState.Checked);
            bool allUnchecked = p.Children.All(c => c.State == CheckState.Unchecked);
            p.State = allChecked ? CheckState.Checked
                : allUnchecked ? (p.IsSource ? CheckState.Indeterminate : CheckState.Unchecked)
                : CheckState.Indeterminate;
        }
    }

    internal void RaiseChanged() => SelectionChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>All sources (deduplicated by path) with their exclusions, in tree order.</summary>
    public IReadOnlyList<SourceDefinition> GetSources()
    {
        var order = new List<string>();
        var byRoot = new Dictionary<string, List<HashSet<string>>>(PathUtil.Comparer);
        foreach (var n in Roots.SelectMany(Flatten).Where(n => n.IsSource))
        {
            var root = PathUtil.Normalize(n.FullPath);
            var excl = new HashSet<string>(PathUtil.Comparer);
            CollectExclusions(n, excl);
            if (!byRoot.TryGetValue(root, out var sets)) { byRoot[root] = sets = []; order.Add(root); }
            sets.Add(excl);
        }
        return order.Select(r =>
        {
            var sets = byRoot[r];
            // Same folder checked in two places: a subfolder stays included if any of the nodes includes it.
            var excl = sets.Skip(1).Aggregate(new HashSet<string>(sets[0], PathUtil.Comparer), (acc, s) => { acc.IntersectWith(s); return acc; });
            return new SourceDefinition(r, excl.OrderBy(x => x, PathUtil.Comparer).ToList());
        }).ToList();
    }

    private static void CollectExclusions(FolderNode n, HashSet<string> excl)
    {
        foreach (var c in n.Children)
        {
            if (c.IsSource) continue;                 // its own source; outer scan skips it anyway
            if (c.State == CheckState.Unchecked) excl.Add(PathUtil.Normalize(c.FullPath));
            else if (c.State == CheckState.Indeterminate) CollectExclusions(c, excl);
        }
    }

    private static IEnumerable<FolderNode> Flatten(FolderNode n) =>
        new[] { n }.Concat(n.Children.SelectMany(Flatten));
}

public sealed class FolderNode : INotifyPropertyChanged
{
    private readonly FolderTree _tree;
    private string _name;
    private CheckState _state;
    private bool _isSource;
    private bool _hasUnrealizedChildren = true;
    private bool _loading;

    internal FolderNode(FolderTree tree, FolderNode? parent, string path, string name, NodeKind kind)
    {
        _tree = tree;
        Parent = parent;
        FullPath = path;
        _name = name;
        Kind = kind;
    }

    public FolderNode? Parent { get; }
    public string FullPath { get; }
    public string Name
    {
        get => _name;
        internal set { if (_name != value) { _name = value; OnPropertyChanged(); } }
    }
    public NodeKind Kind { get; }
    public ObservableCollection<FolderNode> Children { get; } = [];
    public bool ChildrenLoaded { get; private set; }

    public bool HasUnrealizedChildren
    {
        get => _hasUnrealizedChildren;
        private set { if (_hasUnrealizedChildren != value) { _hasUnrealizedChildren = value; OnPropertyChanged(); } }
    }

    public CheckState State
    {
        get => _state;
        internal set { if (_state != value) { _state = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsChecked)); } }
    }

    public bool IsSource
    {
        get => _isSource;
        internal set { if (_isSource != value) { _isSource = value; OnPropertyChanged(); } }
    }

    /// <summary>
    /// For TwoWay checkbox binding. The binding also writes back every value it receives from us,
    /// so only a write that differs from the current state counts as a user click; writes made
    /// while a toggle is in progress are ignored. (A two-state CheckBox clicked while
    /// indeterminate writes false; that click means "check".)
    /// </summary>
    public bool? IsChecked
    {
        get => _state switch { CheckState.Checked => true, CheckState.Unchecked => false, _ => null };
        set
        {
            if (_tree.IsToggling) return;
            bool isClick = value switch
            {
                true => _state != CheckState.Checked,
                false => _state != CheckState.Unchecked,
                null => false,
            };
            if (!isClick) return;
            _tree.Toggle(this);
            // The CheckBox may now show a different value than our state (indeterminate → false); resync it.
            _tree.Post(() => OnPropertyChanged(nameof(IsChecked)));
        }
    }

    /// <summary>Synchronous load (tests / small folders).</summary>
    public void EnsureChildrenLoaded()
    {
        if (ChildrenLoaded) return;
        AddChildren(_tree.LoadChildren(FullPath));
    }

    /// <summary>Lists subfolders on a worker thread, then adds them on the caller's (UI) thread.</summary>
    public async Task EnsureChildrenLoadedAsync()
    {
        if (ChildrenLoaded || _loading) return;
        _loading = true;
        try
        {
            var list = await Task.Run(() => _tree.LoadChildren(FullPath));
            if (!ChildrenLoaded) AddChildren(list);
        }
        finally { _loading = false; }
    }

    private void AddChildren(IReadOnlyList<ChildFolder> list)
    {
        // Children inherit a fully checked/unchecked parent's state.
        var inherited = _state == CheckState.Checked ? CheckState.Checked : CheckState.Unchecked;
        foreach (var c in list)
            Children.Add(new FolderNode(_tree, this, c.Path, c.Name, NodeKind.Folder) { _state = inherited });
        ChildrenLoaded = true;
        HasUnrealizedChildren = false;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public override string ToString() => FullPath;
}

/// <summary>Subfolders for the tree: links/junctions and the Recycle Bin / System Volume Information are hidden.</summary>
public static class FolderLister
{
    internal static readonly HashSet<string> AlwaysSkipped =
        new(StringComparer.OrdinalIgnoreCase) { "$Recycle.Bin", "System Volume Information" };

    public static IReadOnlyList<ChildFolder> ListSubfolders(string path)
    {
        var result = new List<ChildFolder>();
        try
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = false, IgnoreInaccessible = true,
                AttributesToSkip = 0, ReturnSpecialDirectories = false,
            };
            var e = new FileSystemEnumerable<(string Path, string Name, FileAttributes Attr)>(path,
                (ref FileSystemEntry en) => (en.ToFullPath(), en.FileName.ToString(), en.Attributes), opts)
            {
                ShouldIncludePredicate = (ref FileSystemEntry en) => en.IsDirectory,
            };
            foreach (var (p, name, attr) in e)
            {
                if (AlwaysSkipped.Contains(name)) continue;
                if ((attr & FileAttributes.ReparsePoint) != 0 &&
                    FileProbe.GetReparseKind(p) is ReparseKind.SymbolicLink or ReparseKind.JunctionOrMountPoint)
                    continue;
                result.Add(new ChildFolder(p, name));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        return result;
    }
}
