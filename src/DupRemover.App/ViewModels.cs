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

public enum MergeStatus { NeedsPick, Flagged, Keep, Skip }

public sealed class MergeGroupViewModel : INotifyPropertyChanged
{
    private int _selected = -1;
    private string? _flagReason;
    private bool _setByRule;

    public MergeGroupViewModel(GroupViewModel source)
    {
        Source = source;
        Header = source.Header;
        Options = [.. source.Group.Files.Select(f => f.Path), "Keep all / skip group"];
    }

    public GroupViewModel Source { get; }
    public string Header { get; }
    public List<string> Options { get; }
    public int SkipIndex => Options.Count - 1;

    /// <summary>True when the user picked this group's option by hand (not via the rule).</summary>
    public bool IsManual { get; private set; }
    public bool IsResolved => _selected >= 0;
    public bool IsSkipped => _selected == SkipIndex;

    public event EventHandler? Changed;

    /// <summary>Bound TwoWay to RadioButtons. Negative values (container recycling) are ignored.</summary>
    public int SelectedIndex
    {
        get => _selected;
        set
        {
            if (value < 0 || value == _selected) return;
            _selected = value;
            IsManual = true;
            _setByRule = false;
            _flagReason = null;
            NotifyAll();
        }
    }

    public void ApplyRule(RuleOutcome outcome)
    {
        IsManual = false;
        if (outcome.KeepIndex is int i) { _selected = i; _setByRule = true; _flagReason = null; }
        else { _selected = -1; _setByRule = false; _flagReason = outcome.FlagReason; }
        NotifyAll();
    }

    public MergeStatus Status =>
        _selected < 0 ? (_flagReason != null ? MergeStatus.Flagged : MergeStatus.NeedsPick)
        : _selected == SkipIndex ? MergeStatus.Skip : MergeStatus.Keep;

    public string StatusText => Status switch
    {
        MergeStatus.Flagged => "Needs manual pick — " + _flagReason,
        MergeStatus.NeedsPick => "Pick the file to keep, or skip the group",
        MergeStatus.Skip => "Keep all — nothing in this group will be deleted",
        _ => $"Keeping 1 file, deleting {Options.Count - 2}" + (_setByRule ? "  (set by rule)" : "  (picked manually)"),
    };

    private void NotifyAll()
    {
        OnPropertyChanged(nameof(SelectedIndex));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(StatusText));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
