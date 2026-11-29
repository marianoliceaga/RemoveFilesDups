using System.Collections.ObjectModel;
using System.Diagnostics;
using DupRemover.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace DupRemover.App;

public sealed partial class MainWindow : Window
{
    private readonly FolderTree _tree = new();
    private ObservableCollection<GroupViewModel> _groups = [];
    private readonly ObservableCollection<string> _preferred = [];
    private MatchProperties _resultProps;
    private IReadOnlyList<SkippedItem> _skipped = [];

    private bool _scanning;
    private CancellationTokenSource? _scanCts;
    private ScanProgress? _progress;
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _driveTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _drivePollBusy;

    public FolderTree Tree => _tree;

    public MainWindow()
    {
        InitializeComponent();
        Title = "Duplicate File Remover";
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1500, 950));
        SystemBackdrop = new MicaBackdrop();

        _tree.Post = a => DispatcherQueue.TryEnqueue(() => a());
        foreach (var r in DriveCatalog.GetSpecialFolders()) _tree.AddRoot(r);
        foreach (var r in DriveCatalog.GetDrives()) _tree.AddRoot(r);
        _tree.SelectionChanged += (_, _) => RefreshSources();

        MergeViewControl.CancelRequested += (_, _) => CloseMerge();
        MergeViewControl.MergeRequested += async (_, _) => await RunMergeAsync();

        _progressTimer.Tick += (_, _) => UpdateProgress();
        _driveTimer.Tick += async (_, _) => await PollDrivesAsync();
        _driveTimer.Start();

        ShowResults([], [], MatchProperties.None, initial: true);
        RefreshSources();
    }

    // ---------------------------------------------------------------- tree / sources

    private async void FolderTreeView_Expanding(TreeView sender, TreeViewExpandingEventArgs args)
    {
        if (args.Item is FolderNode n) await n.EnsureChildrenLoadedAsync();
    }

    private async Task PollDrivesAsync()
    {
        if (_drivePollBusy) return;
        _drivePollBusy = true;
        try
        {
            var drives = await Task.Run(DriveCatalog.GetDrives);
            _tree.SyncDrives(drives);
        }
        catch { /* drive polling is best-effort */ }
        finally { _drivePollBusy = false; }
    }

    private void RefreshSources()
    {
        var sources = _tree.GetSources();
        SourcesHeader.Text = $"Sources ({sources.Count})";
        SourcesList.ItemsSource = sources.Select(s => s.Exclusions.Count == 0
            ? s.Root
            : $"{s.Root}   ({s.Exclusions.Count} excluded)").ToList();
        UpdateCommandStates();
    }

    private MatchProperties SelectedProperties()
    {
        var p = MatchProperties.None;
        if (PropName.IsChecked == true) p |= MatchProperties.Name;
        if (PropExt.IsChecked == true) p |= MatchProperties.Extension;
        if (PropSize.IsChecked == true) p |= MatchProperties.Size;
        if (PropContent.IsChecked == true) p |= MatchProperties.Content;
        return p;
    }

    private void Option_Click(object sender, RoutedEventArgs e) => UpdateCommandStates();

    private void UpdateCommandStates()
    {
        StartButton.IsEnabled = !_scanning && _tree.GetSources().Count > 0 && SelectedProperties() != MatchProperties.None;
        MergeButton.IsEnabled = !_scanning && _groups.Count > 0;
        TreeHost.IsEnabled = !_scanning;
        OptionsHost.IsEnabled = !_scanning;
    }

    // ---------------------------------------------------------------- scan

    private static long UnitMultiplier(ComboBox c) => c.SelectedIndex switch { 1 => 1L << 10, 2 => 1L << 20, 3 => 1L << 30, _ => 1 };

    private ScanOptions? BuildOptions(out string? error)
    {
        error = null;
        double min = double.IsNaN(MinSizeBox.Value) ? 0 : MinSizeBox.Value;
        long minBytes = (long)Math.Round(min * UnitMultiplier(MinUnit));
        long? maxBytes = double.IsNaN(MaxSizeBox.Value) ? null : (long)Math.Round(MaxSizeBox.Value * UnitMultiplier(MaxUnit));
        if (maxBytes is long mx && mx < minBytes)
        {
            error = "Max size is smaller than min size.";
            return null;
        }
        return new ScanOptions
        {
            Sources = _tree.GetSources(),
            Scope = ScopeWithin.IsChecked == true ? ComparisonScope.WithinEachSource : ComparisonScope.AllSources,
            Properties = SelectedProperties(),
            Filters = new ScanFilters
            {
                MinSize = minBytes,
                MaxSize = maxBytes,
                IncludeExtensions = ScanFilters.ParseExtensions(IncludeExtBox.Text),
                ExcludeExtensions = ScanFilters.ParseExtensions(ExcludeExtBox.Text),
                SkipHidden = SkipHiddenBox.IsChecked == true,
                SkipSystem = SkipSystemBox.IsChecked == true,
            },
        };
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        var options = BuildOptions(out var error);
        if (options == null)
        {
            await ShowMessageAsync("Can't start the scan", error!);
            return;
        }

        ShowResults([], [], MatchProperties.None, initial: true);
        _scanning = true;
        _scanCts = new CancellationTokenSource();
        _progress = new ScanProgress();
        StatusText.Text = "";
        ProgressPanel.Visibility = Visibility.Visible;
        CancelButton.Visibility = Visibility.Visible;
        CancelButton.IsEnabled = true;
        ResultsEmptyText.Text = "Scanning…";
        UpdateCommandStates();
        _progressTimer.Start();

        ScanOutcome outcome;
        ScanResult? result = null;
        string? failure = null;
        var token = _scanCts.Token;
        var progress = _progress;
        try
        {
            result = await Task.Run(() => new Scanner().Run(options, progress, token), token);
            outcome = ScanOutcome.Completed;
        }
        catch (Exception ex) when (IsCancellation(ex))
        {
            outcome = ScanOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            outcome = ScanOutcome.Failed;
            failure = (ex is AggregateException ae ? ae.Flatten().InnerExceptions[0] : ex).Message;
        }

        _progressTimer.Stop();
        _scanning = false;
        ProgressPanel.Visibility = Visibility.Collapsed;
        CancelButton.Visibility = Visibility.Collapsed;
        _scanCts.Dispose();
        _scanCts = null;

        if (MuteBox.IsChecked != true) SystemSound.Play(outcome);

        switch (outcome)
        {
            case ScanOutcome.Completed:
                ShowResults(result!.Groups, result.Skipped, result.Properties, initial: false);
                StatusText.Text = $"Scan completed. {result.FilesCompared:N0} files compared.";
                break;
            case ScanOutcome.Cancelled:
                ResultsEmptyText.Text = "The scan was cancelled. No results are shown.";
                StatusText.Text = "Scan cancelled.";
                break;
            default:
                ResultsEmptyText.Text = "The scan stopped because of an error. No results are shown.";
                StatusText.Text = "Scan stopped by an error.";
                await ShowMessageAsync("The scan stopped because of an error", failure ?? "Unknown error");
                break;
        }
        UpdateCommandStates();
    }

    private static bool IsCancellation(Exception ex) =>
        ex is OperationCanceledException ||
        (ex is AggregateException ae && ae.Flatten().InnerExceptions.All(i => i is OperationCanceledException));

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
        CancelButton.IsEnabled = false;
        PhaseText.Text = "Cancelling…";
    }

    private void UpdateProgress()
    {
        var p = _progress;
        if (p == null || _scanCts?.IsCancellationRequested == true) return;
        switch (p.Phase)
        {
            case ScanPhase.Listing:
                ScanProgressBar.IsIndeterminate = true;
                PhaseText.Text = $"Listing files… {p.FilesFound:N0} found";
                break;
            case ScanPhase.CheckingFiles:
                ScanProgressBar.IsIndeterminate = false;
                ScanProgressBar.Value = p.Total == 0 ? 0 : 100.0 * p.Processed / p.Total;
                PhaseText.Text = $"Checking files… {p.Processed:N0} of {p.Total:N0}";
                break;
            case ScanPhase.Hashing:
                ScanProgressBar.IsIndeterminate = false;
                ScanProgressBar.Value = p.Total == 0 ? 0 : 100.0 * p.Processed / p.Total;
                PhaseText.Text = $"Computing SHA-1… {SizeFormat.Format(p.Processed)} of {SizeFormat.Format(p.Total)}";
                break;
            default:
                ScanProgressBar.IsIndeterminate = true;
                PhaseText.Text = "Grouping duplicates…";
                break;
        }
        CurrentPathText.Text = p.CurrentPath;
    }

    // ---------------------------------------------------------------- results

    private void ShowResults(IReadOnlyList<DuplicateGroup> groups, IReadOnlyList<SkippedItem> skipped, MatchProperties props, bool initial)
    {
        _resultProps = props;
        _groups = new ObservableCollection<GroupViewModel>(groups.Select(g => new GroupViewModel(g, props)));
        ResultsList.ItemsSource = new CollectionViewSource { IsSourceGrouped = true, Source = _groups }.View;
        _skipped = skipped;
        SkippedList.ItemsSource = _skipped;
        Sha1Header.Visibility = props.HasFlag(MatchProperties.Content) ? Visibility.Visible : Visibility.Collapsed;
        if (!initial) ResultsEmptyText.Text = "No duplicate files were found.";
        else ResultsEmptyText.Text = "Choose sources and properties, then start a scan.";
        RefreshResultCounts();
    }

    private void RefreshResultCounts()
    {
        ResultsEmptyText.Visibility = _groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DuplicatesTab.Text = $"Duplicates ({_groups.Count:N0})";
        SkippedTab.Text = $"Skipped files ({_skipped.Count:N0})";
        int files = _groups.Sum(g => g.Count);
        long wasted = _groups.Sum(g => g.Group.WastedSize);
        SummaryText.Text = _groups.Count == 0 ? "" :
            $"{_groups.Count:N0} groups  ·  {files:N0} files  ·  {SizeFormat.Format(wasted)} reclaimable";
        UpdateCommandStates();
    }

    private void ResultsTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        bool dup = sender.SelectedItem == DuplicatesTab;
        DuplicatesPanel.Visibility = dup ? Visibility.Visible : Visibility.Collapsed;
        SkippedPanel.Visibility = dup ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string path) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { _ = ShowMessageAsync("Can't open the folder", ex.Message); }
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string path) return;
        var dp = new DataPackage();
        dp.SetText(path);
        Clipboard.SetContent(dp);
    }

    // ---------------------------------------------------------------- merge

    private void Merge_Click(object sender, RoutedEventArgs e)
    {
        if (_groups.Count == 0) return;
        MergeViewControl.Initialize(_groups, _preferred, AppWindow.Id);
        MergeOverlay.Visibility = Visibility.Visible;
        MainHost.IsEnabled = false;
    }

    private void CloseMerge()
    {
        MergeOverlay.Visibility = Visibility.Collapsed;
        MainHost.IsEnabled = true;
    }

    private async Task RunMergeAsync()
    {
        // Step 1: the log must be writable.
        var writeError = AppFolder.CheckWritable();
        if (writeError != null)
        {
            await ShowMessageAsync("Merge blocked: the app's folder isn't writable",
                $"Before deleting anything, the app writes a log of every deleted and skipped file to its own folder:\n\n{AppFolder.Path}\n\n" +
                $"That folder can't be written to ({writeError}). Move the app to a folder you can write to, or give your account write access to it, then try again.");
            return;
        }

        var plans = new List<GroupPlan>();
        int skippedGroups = 0;
        foreach (var g in MergeViewControl.Groups)
        {
            if (g.IsSkipped) { skippedGroups++; continue; }
            var files = g.Source.Group.Files;
            var keep = files[g.SelectedIndex];
            plans.Add(new GroupPlan(keep, files.Where(f => !ReferenceEquals(f, keep)).ToList()));
        }

        var deleter = new SafeDeleter(new ShellFileRemover(WinRT.Interop.WindowNative.GetWindowHandle(this)), new RecycleBinInfo());
        var summary = deleter.Summarize(plans, skippedGroups);
        if (summary.FileCount == 0)
        {
            await ShowMessageAsync("Nothing to delete", "Every group is set to \"Keep all / skip group\".");
            return;
        }

        // Step 2/3: confirmation, with files that can't be recycled flagged.
        if (!await ConfirmDeletionAsync(summary)) return;

        var approvedPermanent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (summary.Permanent.Count > 0)
        {
            var choice = await ConfirmPermanentAsync(summary.Permanent);
            if (choice == ContentDialogResult.None) return;                     // cancel merge
            if (choice == ContentDialogResult.Primary)
                foreach (var p in summary.Permanent) approvedPermanent.Add(p.Path);
            // Secondary: skip those files, recycle the rest.
        }

        // Steps 4–6: verify, delete, log.
        var report = await RunDeletionWithProgressAsync(deleter, plans, approvedPermanent);
        if (report == null) return;

        // Step 7: update results.
        var deleted = new HashSet<string>(report.Deleted.Select(d => d.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var g in _groups.ToList())
        {
            g.RemovePaths(deleted);
            if (g.Count < 2) _groups.Remove(g);
        }
        RefreshResultCounts();
        CloseMerge();

        int recycled = report.Deleted.Count(d => d.Method == DeletionMethod.RecycleBin);
        int permanent = report.Deleted.Count - recycled;
        var text = $"Deleted {report.Deleted.Count:N0} file(s): {recycled:N0} to the Recycle Bin, {permanent:N0} permanently.\n" +
                   $"Skipped after re-checking: {report.Skipped.Count:N0}\nFailed: {report.Failed.Count:N0}\n\nLog: {report.LogPath}";
        if (report.Cancelled) text = "The merge was cancelled. Files already deleted stay deleted.\n\n" + text;
        var done = NewDialog(report.Cancelled ? "Merge cancelled" : "Merge finished", text);
        done.PrimaryButtonText = "Open log";
        done.CloseButtonText = "OK";
        done.DefaultButton = ContentDialogButton.Close;
        if (await done.ShowAsync() == ContentDialogResult.Primary)
        {
            try { Process.Start(new ProcessStartInfo(report.LogPath) { UseShellExecute = true }); } catch { }
        }
    }

    private async Task<bool> ConfirmDeletionAsync(DeletionSummary s)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = $"Files to delete: {s.FileCount:N0}" });
        panel.Children.Add(new TextBlock { Text = $"Total size: {SizeFormat.Format(s.TotalBytes)}  ({s.TotalBytes:N0} bytes)" });
        panel.Children.Add(new TextBlock { Text = $"Groups skipped: {s.GroupsSkipped:N0}" });
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            Text = "Files go to the Recycle Bin. Each file and the file being kept are re-checked right before deletion; files that no longer match are skipped.",
        });
        if (s.Permanent.Count > 0)
        {
            panel.Children.Add(new InfoBar
            {
                IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning,
                Title = $"{s.Permanent.Count:N0} file(s) can't go to the Recycle Bin",
                Message = "They would be deleted permanently. You'll be asked to confirm that separately.",
            });
            panel.Children.Add(PermanentList(s.Permanent));
        }
        var dlg = NewDialog("Delete duplicate files?", panel);
        dlg.PrimaryButtonText = "Delete";
        dlg.CloseButtonText = "Cancel";
        dlg.DefaultButton = ContentDialogButton.Close;
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task<ContentDialogResult> ConfirmPermanentAsync(IReadOnlyList<PermanentItem> items)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = $"{items.Count:N0} file(s) ({SizeFormat.Format(items.Sum(i => i.Size))}) are on a drive without a Recycle Bin, or can't be recycled. " +
                   "Deleting them is permanent: they can't be restored from the Recycle Bin.",
        });
        panel.Children.Add(PermanentList(items));
        var dlg = NewDialog("Delete these files permanently?", panel);
        dlg.PrimaryButtonText = "Delete permanently";
        dlg.SecondaryButtonText = "Skip these files";
        dlg.CloseButtonText = "Cancel merge";
        dlg.DefaultButton = ContentDialogButton.Close;
        return await dlg.ShowAsync();
    }

    private static FrameworkElement PermanentList(IReadOnlyList<PermanentItem> items)
    {
        var list = new ListView { MaxHeight = 220, SelectionMode = ListViewSelectionMode.None };
        list.ItemsSource = items.Select(i => $"{i.Path}  —  {i.Reason}").ToList();
        return list;
    }

    private async Task<DeletionReport?> RunDeletionWithProgressAsync(SafeDeleter deleter, List<GroupPlan> plans, ISet<string> approvedPermanent)
    {
        var cts = new CancellationTokenSource();
        var progress = new DeletionProgress();
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, IsIndeterminate = true };
        var pathText = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12 };
        var countText = new TextBlock();
        var dlg = NewDialog("Deleting files…", new StackPanel { Spacing = 8, Width = 480, Children = { countText, bar, pathText } });
        dlg.CloseButtonText = "Cancel";
        dlg.CloseButtonClick += (_, _) => cts.Cancel();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            if (progress.Total > 0) { bar.IsIndeterminate = false; bar.Value = 100.0 * progress.Done / progress.Total; }
            countText.Text = $"{progress.Done:N0} of {progress.Total:N0}";
            pathText.Text = progress.CurrentPath;
        };
        timer.Start();

        var logPath = SafeDeleter.NewLogPath();
        var props = _resultProps;
        var work = RunOnStaThread(() => deleter.Run(plans, props, approvedPermanent, logPath, progress, cts.Token));
        var shown = dlg.ShowAsync();
        DeletionReport? report = null;
        try { report = await work; }
        catch (Exception ex)
        {
            timer.Stop();
            dlg.Hide();
            await shown;
            await ShowMessageAsync("The merge stopped because of an error", ex.Message + $"\n\nLog: {logPath}");
            return null;
        }
        timer.Stop();
        dlg.Hide();
        await shown;
        return report;
    }

    /// <summary>The shell's Recycle Bin API expects a single-threaded apartment.</summary>
    private static Task<T> RunOnStaThread<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception e) { tcs.SetException(e); }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return tcs.Task;
    }

    // ---------------------------------------------------------------- dialogs

    private ContentDialog NewDialog(string title, object content) => new()
    {
        Title = title,
        Content = content is string s ? new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } : content,
        XamlRoot = Content.XamlRoot,
        Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
    };

    private async Task ShowMessageAsync(string title, string message)
    {
        var dlg = NewDialog(title, message);
        dlg.CloseButtonText = "OK";
        await dlg.ShowAsync();
    }
}
