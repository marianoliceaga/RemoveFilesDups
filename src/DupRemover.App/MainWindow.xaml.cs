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
        MergeViewControl.MergeRequested += async (_, r) => await RunBaseMergeAsync(r);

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

    // ---------------------------------------------------------------- merge into BASE

    private void Merge_Click(object sender, RoutedEventArgs e)
    {
        if (_groups.Count == 0) return;
        MergeViewControl.Initialize(_groups, AppWindow.Id);
        MergeOverlay.Visibility = Visibility.Visible;
        MainHost.IsEnabled = false;
    }

    private void CloseMerge()
    {
        MergeOverlay.Visibility = Visibility.Collapsed;
        MainHost.IsEnabled = true;
    }

    private async Task RunBaseMergeAsync(BaseMergeRequest request)
    {
        // The log must be writable before anything is touched.
        var writeError = AppFolder.CheckWritable();
        if (writeError != null)
        {
            await ShowMessageAsync("Merge blocked: the app's folder isn't writable",
                $"Before changing anything, the app writes a log of every moved, deleted and skipped file to its own folder:\n\n{AppFolder.Path}\n\n" +
                $"That folder can't be written to ({writeError}). Move the app to a folder you can write to, or give your account write access to it, then try again.");
            return;
        }

        var merger = new BaseMerger(new ShellFileRemover(WinRT.Interop.WindowNative.GetWindowHandle(this)), new RecycleBinInfo());

        // Check every file of the other folders against BASE (SHA-1).
        var plan = await RunWithProgressAsync("Comparing the folders with BASE…",
            (progress, ct) => merger.Analyze(request.Base, request.Folders, request.SkippedFiles, progress, ct),
            "Couldn't compare the folders with BASE", null);
        if (plan == null) return;   // cancelled or failed

        if (plan.Count(BaseAction.DeleteRedundant) == 0 && plan.Count(BaseAction.MoveIn) == 0)
        {
            await ShowMessageAsync("Nothing to do", plan.Items.Count == 0
                ? "The selected folders have no files."
                : "None of the files in the selected folders can be handled; they're all left in place.");
            return;
        }

        if (!await ConfirmBaseMergeAsync(plan)) return;

        var approvedPermanent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (plan.Permanent.Count > 0)
        {
            var choice = await ConfirmPermanentAsync(plan.Permanent);
            if (choice == ContentDialogResult.None) return;
            if (choice == ContentDialogResult.Primary)
                foreach (var p in plan.Permanent) approvedPermanent.Add(p.Path);
        }

        var logPath = AppFolder.NewLogPath();
        var report = await RunWithProgressAsync("Merging into BASE…",
            (progress, ct) => merger.Execute(plan, approvedPermanent, logPath, progress, ct),
            "The merge stopped because of an error", logPath);
        if (report == null) return;

        // Update results in place: moved files get their BASE path, deleted copies go, single-file groups go.
        var moved = report.Moved.ToDictionary(m => m.Source, m => m.Target, StringComparer.OrdinalIgnoreCase);
        var deleted = new HashSet<string>(report.Deleted.Select(d => d.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var g in _groups.ToList())
        {
            g.ApplyMoves(moved, deleted);
            if (g.Count < 2) _groups.Remove(g);
        }
        RefreshResultCounts();
        if (_groups.Count > 0) MergeViewControl.Initialize(_groups, AppWindow.Id);
        else CloseMerge();

        int recycled = report.Deleted.Count(d => d.Method == DeletionMethod.RecycleBin);
        var text = $"Moved into BASE: {report.Moved.Count:N0}\n" +
                   $"Deleted (already in BASE): {report.Deleted.Count:N0}  ({recycled:N0} to the Recycle Bin, {report.Deleted.Count - recycled:N0} permanently)\n" +
                   $"Left in place: {report.Skipped.Count:N0}\n" +
                   $"Failed: {report.Failed.Count:N0}\n" +
                   $"Folders removed: {report.RemovedFolders.Count:N0}\n";
        if (report.KeptFolders.Count > 0)
            text += "\nFolders kept because they aren't empty:\n" + string.Join("\n", report.KeptFolders.Select(k => $"  {k.Path}  ({k.Reason})")) + "\n";
        text += $"\nLog: {report.LogPath}";
        if (report.Cancelled) text = "The merge was cancelled. Files already moved or deleted stay that way.\n\n" + text;
        var done = NewDialog(report.Cancelled ? "Merge cancelled" : "Merge finished", text);
        done.PrimaryButtonText = "Open log";
        done.CloseButtonText = "OK";
        done.DefaultButton = ContentDialogButton.Close;
        if (await done.ShowAsync() == ContentDialogResult.Primary)
        {
            try { Process.Start(new ProcessStartInfo(report.LogPath) { UseShellExecute = true }); } catch { }
        }
    }

    private async Task<bool> ConfirmBaseMergeAsync(BaseMergePlan plan)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = $"BASE (kept as is):  {plan.Base}\n\nFolders merged into BASE, then deleted once empty:\n" +
                   string.Join("\n", plan.Folders.Select(f => "  " + f)),
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"Already in BASE, deleted from the other folders: {plan.Count(BaseAction.DeleteRedundant):N0}  ({SizeFormat.Format(plan.Bytes(BaseAction.DeleteRedundant))})\n" +
                   $"Not in BASE yet, moved into BASE: {plan.Count(BaseAction.MoveIn):N0}  ({SizeFormat.Format(plan.Bytes(BaseAction.MoveIn))})" +
                   (plan.RenamedCount > 0 ? $"\n    of which renamed \"name (2)\" because a different file has the name: {plan.RenamedCount:N0}" : "") +
                   $"\nLeft in place (their folders are kept): {plan.Count(BaseAction.Skip):N0}",
        });
        var renamed = plan.Items.Where(i => i.Action == BaseAction.MoveIn && i.Renamed).ToList();
        if (renamed.Count > 0)
        {
            panel.Children.Add(new TextBlock { Text = "Renamed when moved into BASE:", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
            panel.Children.Add(new ListView
            {
                MaxHeight = 140, SelectionMode = ListViewSelectionMode.None,
                ItemsSource = renamed.Select(i => $"{i.Source}  →  {i.Target}").ToList(),
            });
        }
        var left = plan.Items.Where(i => i.Action == BaseAction.Skip).ToList();
        if (left.Count > 0)
        {
            panel.Children.Add(new TextBlock { Text = "Left in place:", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
            panel.Children.Add(new ListView
            {
                MaxHeight = 140, SelectionMode = ListViewSelectionMode.None,
                ItemsSource = left.Select(i => $"{i.Source}  —  {i.Reason}").ToList(),
            });
        }
        if (plan.Permanent.Count > 0)
        {
            panel.Children.Add(new InfoBar
            {
                IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning,
                Title = $"{plan.Permanent.Count:N0} file(s) can't go to the Recycle Bin",
                Message = "They would be deleted permanently. You'll be asked to confirm that separately.",
            });
        }
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            Text = "Nothing in BASE is deleted or overwritten. Each file is re-checked (SHA-1) right before it is deleted. Moves to another drive copy the file, verify the copy's SHA-1, then remove the original.",
        });
        var dlg = NewDialog("Merge into BASE?", new ScrollViewer { Content = panel, MaxHeight = 540 });
        dlg.PrimaryButtonText = "Merge";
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
                   "Deleting them is permanent: they can't be restored from the Recycle Bin. Their content is already in BASE.",
        });
        var list = new ListView { MaxHeight = 220, SelectionMode = ListViewSelectionMode.None };
        list.ItemsSource = items.Select(i => $"{i.Path}  —  {i.Reason}").ToList();
        panel.Children.Add(list);
        var dlg = NewDialog("Delete these files permanently?", panel);
        dlg.PrimaryButtonText = "Delete permanently";
        dlg.SecondaryButtonText = "Skip these files";
        dlg.CloseButtonText = "Cancel merge";
        dlg.DefaultButton = ContentDialogButton.Close;
        return await dlg.ShowAsync();
    }

    /// <summary>
    /// Runs work on an STA thread (the shell's Recycle Bin API needs one) behind a modal progress dialog with Cancel.
    /// Returns null when the work threw (the error is shown, unless it was a cancellation).
    /// </summary>
    private async Task<T?> RunWithProgressAsync<T>(string title, Func<DeletionProgress, CancellationToken, T> work,
        string errorTitle, string? logPath) where T : class
    {
        using var cts = new CancellationTokenSource();
        var progress = new DeletionProgress();
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, IsIndeterminate = true };
        var pathText = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12 };
        var countText = new TextBlock();
        var dlg = NewDialog(title, new StackPanel { Spacing = 8, Width = 480, Children = { countText, bar, pathText } });
        dlg.CloseButtonText = "Cancel";
        dlg.CloseButtonClick += (_, _) => cts.Cancel();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            if (progress.Total > 0)
            {
                bar.IsIndeterminate = false;
                bar.Value = 100.0 * progress.Done / progress.Total;
                countText.Text = $"{progress.Done:N0} of {progress.Total:N0}";
            }
            else countText.Text = progress.Done > 0 ? $"{progress.Done:N0} files" : "";
            pathText.Text = progress.CurrentPath;
        };
        timer.Start();

        var task = RunOnStaThread(() => work(progress, cts.Token));
        var shown = dlg.ShowAsync();
        T? result = null;
        Exception? error = null;
        try { result = await task; }
        catch (Exception ex) { error = ex; }
        timer.Stop();
        dlg.Hide();
        await shown;
        if (error != null && !IsCancellation(error))
            await ShowMessageAsync(errorTitle, error.Message + (logPath != null ? $"\n\nLog: {logPath}" : ""));
        return result;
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
