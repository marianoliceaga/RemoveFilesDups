using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using DupRemover.Core;
using Microsoft.UI.Xaml;

namespace DupRemover.App;

public sealed class FileRowViewModel
{
    public FileRowViewModel(FileRecord record, bool showSha1)
    {
        Record = record;
        ShowSha1 = showSha1 ? Visibility.Visible : Visibility.Collapsed;
    }

    public FileRecord Record { get; }
    public string Path => Record.Path;
    public string SizeText => SizeFormat.Format(Record.Size);
    public string SizeTooltip => Loc.F("Row.Bytes", Record.Size);
    public string ModifiedText => Record.LastWriteUtc.ToLocalTime().ToString("g", Loc.Culture);
    public string Sha1 => Record.Sha1 ?? "";
    public Visibility ShowSha1 { get; }
}

/// <summary>A results group: the collection itself is the group's rows (for a grouped CollectionViewSource).</summary>
public sealed class GroupViewModel : ObservableCollection<FileRowViewModel>
{
    private string _header = "";

    public GroupViewModel(DuplicateGroup group, MatchProperties props)
    {
        Group = group;
        Props = props;
        bool sha = props.HasFlag(MatchProperties.Content);
        foreach (var f in group.Files) Add(new FileRowViewModel(f, sha));
        RefreshHeader();
    }

    public DuplicateGroup Group { get; }
    public MatchProperties Props { get; }

    public string Header
    {
        get => _header;
        private set { _header = value; OnPropertyChanged(new PropertyChangedEventArgs(nameof(Header))); }
    }

    public void RemovePaths(ISet<string> paths)
    {
        foreach (var row in this.Where(r => paths.Contains(r.Path)).ToList()) Remove(row);
        Group.Files.RemoveAll(f => paths.Contains(f.Path));
        RefreshHeader();
    }

    /// <summary>Rewrites moved paths and drops deleted files.</summary>
    public void ApplyMoves(IReadOnlyDictionary<string, string> moved, ISet<string> deleted)
    {
        bool sha = Props.HasFlag(MatchProperties.Content);
        var updated = Group.Files
            .Where(f => !deleted.Contains(f.Path))
            .Select(f => moved.TryGetValue(f.Path, out var to) ? f.WithPath(to) : f)
            .OrderBy(f => f.Path, PathUtil.Comparer)
            .ToList();
        Group.Files.Clear();
        Group.Files.AddRange(updated);
        ClearItems();
        foreach (var f in updated) Add(new FileRowViewModel(f, sha));
        RefreshHeader();
    }

    public void RefreshHeader() => Header = Group.Files.Count > 0 ? GroupHeader.Build(Group, Props) : "";
}

public enum CellKind { None, Base, Other, OtherLeftInPlace }

/// <summary>One cell of the presence matrix: does this group have a copy in folder #n?</summary>
public sealed record MatrixCell(CellKind Kind, string Tooltip);

/// <summary>A numbered column / folder: 1 = BASE, 2..N = ticked other folders in the order they were added.</summary>
public sealed record NumberedFolder(int Number, string Path)
{
    public bool IsBase => Number == 1;
    public string NumberText => Number.ToString();
}

/// <summary>One results group as a row of the presence matrix.</summary>
public sealed class BaseGroupViewModel : INotifyPropertyChanged
{
    private bool _skip;
    private List<MatrixCell> _cells = [];
    private string _elsewhere = "";
    private string _pathsTooltip = "";

    public BaseGroupViewModel(GroupViewModel source)
    {
        Source = source;
    }

    public GroupViewModel Source { get; }
    public string Header => Source.Header;

    /// <summary>After a language change: the header is rebuilt by the source group.</summary>
    public void RefreshHeader() => OnPropertyChanged(nameof(Header));
    public IEnumerable<string> Paths => Source.Group.Files.Select(f => f.Path);

    public event EventHandler? Changed;

    /// <summary>"Skip this group": its files outside BASE stay where they are (so their folders are kept).</summary>
    public bool Skip
    {
        get => _skip;
        set
        {
            if (_skip == value) return;
            _skip = value;
            OnPropertyChanged();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public List<MatrixCell> Cells { get => _cells; private set { _cells = value; OnPropertyChanged(); } }

    /// <summary>Copies outside every numbered folder (they get no number), e.g. "+1 elsewhere".</summary>
    public string ElsewhereText { get => _elsewhere; private set { _elsewhere = value; OnPropertyChanged(); OnPropertyChanged(nameof(ElsewhereVisibility)); } }
    public Visibility ElsewhereVisibility => _elsewhere.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string PathsTooltip { get => _pathsTooltip; private set { _pathsTooltip = value; OnPropertyChanged(); } }

    /// <summary>Folder number of a path (deepest numbered folder containing it), or null.</summary>
    public static int? NumberOf(string path, IReadOnlyList<NumberedFolder> columns) =>
        columns.Where(c => PathUtil.IsSameOrUnder(path, c.Path)).OrderByDescending(c => c.Path.Length).Select(c => (int?)c.Number).FirstOrDefault();

    public void SetColumns(IReadOnlyList<NumberedFolder> columns)
    {
        var numbers = Paths.Select(p => (Path: p, Number: NumberOf(p, columns))).ToList();
        Cells = columns.Select(c =>
        {
            var here = numbers.Where(x => x.Number == c.Number).Select(x => x.Path).ToList();
            if (here.Count == 0) return new MatrixCell(CellKind.None, Loc.F("Matrix.NoCopy", c.Number));
            var kind = c.IsBase ? CellKind.Base : _skip ? CellKind.OtherLeftInPlace : CellKind.Other;
            return new MatrixCell(kind, string.Join("\n", here));
        }).ToList();
        int outside = numbers.Count(x => x.Number == null);
        ElsewhereText = outside == 0 ? "" : Loc.F("Matrix.Elsewhere", outside);
        PathsTooltip = string.Join("\n", numbers.Select(x => $"{(x.Number?.ToString() ?? "–"),2}  {x.Path}"));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>A folder to merge into BASE and then delete.</summary>
public sealed class OtherFolderViewModel : INotifyPropertyChanged
{
    private string _path;
    private bool _include = true;
    private string? _error;
    private int? _number;

    public OtherFolderViewModel(string path, bool isManual, int order)
    {
        _path = path;
        IsManual = isManual;
        Order = order;
    }

    public bool IsManual { get; }
    /// <summary>When the folder was added; numbers 2..N follow this order.</summary>
    public int Order { get; }
    public event EventHandler? Changed;

    public string Path
    {
        get => _path;
        set { if (_path != value) { _path = value; OnPropertyChanged(); Changed?.Invoke(this, EventArgs.Empty); } }
    }

    public bool Include
    {
        get => _include;
        set { if (_include != value) { _include = value; OnPropertyChanged(); Changed?.Invoke(this, EventArgs.Empty); } }
    }

    public string? Error
    {
        get => _error;
        set { if (_error != value) { _error = value; OnPropertyChanged(); OnPropertyChanged(nameof(ErrorVisibility)); } }
    }

    /// <summary>2..N for ticked, valid folders; null (no number) otherwise.</summary>
    public int? Number
    {
        get => _number;
        set { if (_number != value) { _number = value; OnPropertyChanged(); OnPropertyChanged(nameof(NumberText)); OnPropertyChanged(nameof(NumberVisibility)); } }
    }

    public string NumberText => _number?.ToString() ?? "";
    public Visibility NumberVisibility => _number == null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ErrorVisibility => _error == null ? Visibility.Collapsed : Visibility.Visible;
    public bool IsUsable => _include && _error == null;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}