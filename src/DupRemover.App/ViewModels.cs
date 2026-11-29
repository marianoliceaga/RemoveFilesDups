using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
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
    public string SizeTooltip => $"{Record.Size:N0} bytes";
    public string ModifiedText => Record.LastWriteUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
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

public enum BaseStatus { NoBase, InBase, NotInBase, Skipped }

/// <summary>One results group as shown on the "Merge into BASE" screen.</summary>
public sealed class BaseGroupViewModel : INotifyPropertyChanged
{
    private bool _skip;
    private string? _base;

    public BaseGroupViewModel(GroupViewModel source)
    {
        Source = source;
        Header = source.Header;
    }

    public GroupViewModel Source { get; }
    public string Header { get; }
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
            Notify();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetBase(string? basePath)
    {
        _base = basePath;
        Notify();
    }

    private int InBaseCount => _base == null ? 0 : Paths.Count(p => PathUtil.IsSameOrUnder(p, _base));

    public BaseStatus Status => _skip ? BaseStatus.Skipped : _base == null ? BaseStatus.NoBase
        : InBaseCount > 0 ? BaseStatus.InBase : BaseStatus.NotInBase;

    public string StatusText
    {
        get
        {
            int total = Source.Group.Files.Count, inBase = InBaseCount;
            return Status switch
            {
                BaseStatus.Skipped => "Skipped — nothing in this group is touched",
                BaseStatus.NoBase => "Choose a BASE folder",
                BaseStatus.InBase => $"{inBase} cop{(inBase == 1 ? "y" : "ies")} in BASE; the {total - inBase} outside BASE are deleted if they're in a merged folder",
                _ => "No copy in BASE yet; if a copy is in a merged folder, one is moved into BASE and the rest are deleted",
            };
        }
    }

    /// <summary>Paths with a marker for the ones inside BASE.</summary>
    public List<string> PathLines => Paths.Select(p => (_base != null && PathUtil.IsSameOrUnder(p, _base) ? "BASE   " : "            ") + p).ToList();

    private void Notify()
    {
        OnPropertyChanged(nameof(Skip));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(PathLines));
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

    public OtherFolderViewModel(string path, bool isManual)
    {
        _path = path;
        IsManual = isManual;
    }

    public bool IsManual { get; }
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

    public Visibility ErrorVisibility => _error == null ? Visibility.Collapsed : Visibility.Visible;
    public bool IsUsable => _include && _error == null;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}