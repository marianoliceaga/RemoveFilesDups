using System.Collections.ObjectModel;
using DupRemover.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DupRemover.App;

public sealed record BaseMergeRequest(string Base, IReadOnlyList<string> Folders, ISet<string> SkippedFiles);

public sealed partial class MergeView : UserControl
{
    private List<BaseGroupViewModel> _groups = [];
    private readonly ObservableCollection<OtherFolderViewModel> _folders = [];
    private WindowId _windowId;
    private string? _base;

    public event EventHandler? CancelRequested;
    public event EventHandler<BaseMergeRequest>? MergeRequested;

    public MergeView()
    {
        InitializeComponent();
        FoldersList.ItemsSource = _folders;
        _folders.CollectionChanged += (_, _) => UpdateState();
    }

    /// <summary>Shows the groups; keeps the BASE path and hand-added folders from the last time.</summary>
    public void Initialize(IEnumerable<GroupViewModel> groups, WindowId windowId)
    {
        _windowId = windowId;
        foreach (var g in _groups) g.Changed -= Group_Changed;
        _groups = groups.Select(g => new BaseGroupViewModel(g)).ToList();
        foreach (var g in _groups) { g.Changed += Group_Changed; g.SetBase(_base); }
        GroupsList.ItemsSource = _groups;
        RebuildFolders();
    }

    private void Group_Changed(object? s, EventArgs e) => UpdateState();

    // ---- BASE

    private void BaseBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var text = BaseBox.Text.Trim();
        var error = text.Length == 0 ? null : BaseMerger.ValidateBase(text);
        BaseErrorText.Text = error ?? "";
        _base = text.Length > 0 && error == null ? PathUtil.Normalize(text) : null;
        foreach (var g in _groups) g.SetBase(_base);
        RebuildFolders();
    }

    private async void BrowseBase_Click(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync() is string p) BaseBox.Text = p;
    }

    // ---- other folders

    /// <summary>Suggestions for the current BASE plus the folders added by hand.</summary>
    private void RebuildFolders()
    {
        var manual = _folders.Where(f => f.IsManual).ToList();
        var unticked = new HashSet<string>(_folders.Where(f => !f.Include).Select(f => f.Path), PathUtil.Comparer);
        foreach (var f in _folders) f.Changed -= Folder_Changed;
        _folders.Clear();
        if (_base != null)
        {
            foreach (var p in BaseMerger.SuggestFolders(_base, _groups.Select(g => g.Paths.ToList())))
                AddFolderVm(new OtherFolderViewModel(p, isManual: false) { Include = !unticked.Contains(p) });
        }
        foreach (var m in manual) AddFolderVm(m);
        Revalidate();
    }

    private void AddFolderVm(OtherFolderViewModel vm)
    {
        if (_folders.Any(f => f.Path.Equals(vm.Path, StringComparison.OrdinalIgnoreCase))) return;
        vm.Changed += Folder_Changed;
        _folders.Add(vm);
    }

    private void Folder_Changed(object? s, EventArgs e) => Revalidate();

    /// <summary>Errors per folder, and folders that sit inside another listed folder are dropped.</summary>
    private void Revalidate()
    {
        foreach (var f in _folders.ToList())
        {
            var outer = _folders.FirstOrDefault(o => !ReferenceEquals(o, f) && o.Include &&
                                                     PathUtil.IsSameOrUnder(f.Path, o.Path));
            if (outer != null) { f.Changed -= Folder_Changed; _folders.Remove(f); }
        }
        foreach (var f in _folders)
            f.Error = _base == null ? "Choose BASE first" : BaseMerger.ValidateFolder(_base, f.Path);
        UpdateState();
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync() is not string p) return;
        AddFolderVm(new OtherFolderViewModel(PathUtil.Normalize(p), isManual: true));
        Revalidate();
    }

    private void UpLevel_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not OtherFolderViewModel vm) return;
        var parent = Path.GetDirectoryName(vm.Path);
        if (!string.IsNullOrEmpty(parent)) vm.Path = parent;
    }

    private void RemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not OtherFolderViewModel vm) return;
        vm.Changed -= Folder_Changed;
        _folders.Remove(vm);
        Revalidate();
    }

    private async Task<string?> PickFolderAsync()
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(_windowId);
        var result = await picker.PickSingleFolderAsync();
        return result?.Path;
    }

    // ---- footer

    private void UpdateState()
    {
        FoldersEmptyText.Visibility = _folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int usable = _folders.Count(f => f.IsUsable);
        int skipped = _groups.Count(g => g.Skip);
        int inBase = _groups.Count(g => g.Status == BaseStatus.InBase);
        FooterText.Text = _base == null
            ? "Choose the BASE folder."
            : $"{usable} folder(s) to merge  ·  {_groups.Count} groups ({inBase} with a copy in BASE, {skipped} skipped)";
        MergeButton.IsEnabled = _base != null && usable > 0;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke(this, EventArgs.Empty);

    private void Merge_Click(object sender, RoutedEventArgs e)
    {
        if (_base == null) return;
        var skippedFiles = new HashSet<string>(_groups.Where(g => g.Skip).SelectMany(g => g.Paths), PathUtil.Comparer);
        MergeRequested?.Invoke(this, new BaseMergeRequest(_base, _folders.Where(f => f.IsUsable).Select(f => f.Path).ToList(), skippedFiles));
    }
}
