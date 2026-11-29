using System.Collections.ObjectModel;
using DupRemover.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DupRemover.App;

public sealed partial class MergeView : UserControl
{
    private ObservableCollection<string> _preferred = [];
    private List<MergeGroupViewModel> _groups = [];
    private WindowId _windowId;

    public event EventHandler? CancelRequested;
    public event EventHandler? MergeRequested;
    public event EventHandler<(string Origin, string Destination)>? MoveFolderRequested;

    public IReadOnlyList<MergeGroupViewModel> Groups => _groups;

    public MergeView()
    {
        InitializeComponent();
    }

    /// <param name="preferred">Kept by the main window so the list survives reopening during this session.</param>
    public void Initialize(IEnumerable<GroupViewModel> groups, ObservableCollection<string> preferred, WindowId windowId)
    {
        _windowId = windowId;
        _preferred = preferred;
        PreferredList.ItemsSource = _preferred;
        _preferred.CollectionChanged -= Preferred_CollectionChanged;
        _preferred.CollectionChanged += Preferred_CollectionChanged;

        foreach (var g in _groups) g.Changed -= Group_Changed;
        _groups = groups.Select(g => new MergeGroupViewModel(g)).ToList();
        foreach (var g in _groups) g.Changed += Group_Changed;
        GroupsList.ItemsSource = _groups;

        DriveCombo.ItemsSource = DriveCatalog.GetDrives().Select(d => d.Path).ToList();
        RuleResultText.Text = "";
        UpdateButtons();
        UpdateFooter();
    }

    private void Preferred_CollectionChanged(object? s, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => UpdateButtons();
    private void Group_Changed(object? s, EventArgs e) => UpdateFooter();
    private void PreferredList_SelectionChanged(object s, SelectionChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        int i = PreferredList.SelectedIndex;
        MoveUpButton.IsEnabled = i > 0;
        MoveDownButton.IsEnabled = i >= 0 && i < _preferred.Count - 1;
        RemoveButton.IsEnabled = i >= 0;
        ApplyRuleButton.IsEnabled = _preferred.Count > 0 && _groups.Count > 0;
        PreferredEmptyText.Visibility = _preferred.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateFooter()
    {
        int resolved = _groups.Count(g => g.IsResolved);
        int skipped = _groups.Count(g => g.IsSkipped);
        int pending = _groups.Count - resolved;
        int toDelete = _groups.Where(g => g.IsResolved && !g.IsSkipped).Sum(g => g.Options.Count - 2);
        FooterText.Text = $"{_groups.Count} groups  ·  {pending} need a pick  ·  {skipped} skipped  ·  {toDelete} files to delete";
        MergeButton.IsEnabled = _groups.Count > 0 && pending == 0;
    }

    private void AddLocation(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var norm = PathUtil.Normalize(path);
        if (_preferred.Any(p => p.Equals(norm, StringComparison.OrdinalIgnoreCase))) return;
        _preferred.Add(norm);
        PreferredList.SelectedIndex = _preferred.Count - 1;
    }

    private async Task<string?> PickFolderAsync()
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(_windowId);
        var result = await picker.PickSingleFolderAsync();
        return result?.Path;
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e) => AddLocation(await PickFolderAsync());

    // ---- Move folder into destination

    private async void BrowseOrigin_Click(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync() is string p) OriginBox.Text = p;
    }

    private async void BrowseDestination_Click(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync() is string p) DestinationBox.Text = p;
    }

    private void MovePaths_TextChanged(object sender, TextChangedEventArgs e) => UpdateMovePreview();

    private void UpdateMovePreview()
    {
        string o = OriginBox.Text.Trim(), d = DestinationBox.Text.Trim();
        if (o.Length == 0 && d.Length == 0)
        {
            MovePreviewText.Text = "";
            MoveFolderButton.IsEnabled = false;
            return;
        }
        var error = FolderMerger.Validate(o, d);
        MoveFolderButton.IsEnabled = error == null;
        MovePreviewText.Text = error ?? $@"{PathUtil.Normalize(o).TrimEnd('\\')}\…  →  {PathUtil.Normalize(d).TrimEnd('\\')}\…";
    }

    private void MoveFolder_Click(object sender, RoutedEventArgs e) =>
        MoveFolderRequested?.Invoke(this, (OriginBox.Text.Trim(), DestinationBox.Text.Trim()));

    /// <summary>After a folder move: show the updated groups, clear the move fields.</summary>
    public void Refresh(IEnumerable<GroupViewModel> groups)
    {
        Initialize(groups, _preferred, _windowId);
        OriginBox.Text = "";
        DestinationBox.Text = "";
    }

    private void AddDrive_Click(object sender, RoutedEventArgs e) => AddLocation(DriveCombo.SelectedItem as string);

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        int i = PreferredList.SelectedIndex;
        if (i < 0) return;
        _preferred.RemoveAt(i);
        if (_preferred.Count > 0) PreferredList.SelectedIndex = Math.Min(i, _preferred.Count - 1);
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e) => Move(-1);
    private void MoveDown_Click(object sender, RoutedEventArgs e) => Move(+1);

    private void Move(int delta)
    {
        int i = PreferredList.SelectedIndex, j = i + delta;
        if (i < 0 || j < 0 || j >= _preferred.Count) return;
        _preferred.Move(i, j);
        PreferredList.SelectedIndex = j;
    }

    private void ApplyRule_Click(object sender, RoutedEventArgs e)
    {
        int manual = _groups.Count(g => g.IsManual);
        if (manual == 0) { ApplyRule(); return; }

        var flyout = new Flyout();
        var replace = new Button { Content = "Replace manual picks", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        replace.Click += (_, _) => { flyout.Hide(); ApplyRule(); };
        flyout.Content = new StackPanel
        {
            Spacing = 12, MaxWidth = 320,
            Children =
            {
                new TextBlock { TextWrapping = TextWrapping.Wrap,
                    Text = $"{manual} group(s) have a manual pick. Applying the rule to all groups replaces them." },
                replace,
            },
        };
        flyout.ShowAt(ApplyRuleButton);
    }

    private void ApplyRule()
    {
        var ranked = _preferred.ToList();
        int resolved = 0, flagged = 0;
        foreach (var g in _groups)
        {
            var outcome = PreferredLocationRule.Evaluate(g.Source.Group.Files.Select(f => f.Path).ToList(), ranked);
            g.ApplyRule(outcome);
            if (outcome.NeedsManualPick) flagged++; else resolved++;
        }
        RuleResultText.Text = $"Rule applied: {resolved} group(s) resolved, {flagged} need a manual pick.";
        UpdateFooter();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke(this, EventArgs.Empty);
    private void Merge_Click(object sender, RoutedEventArgs e) => MergeRequested?.Invoke(this, EventArgs.Empty);
}
