using System.Collections.ObjectModel;
using System.Diagnostics;
using DupRemover.Core;
using Microsoft.UI;
using Microsoft.UI.Windowing;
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
    private bool _shortcutOffered;

    // Texts that depend on what happened (re-evaluated when the language changes).
    private Func<string> _statusText = () => "";
    private Func<string> _emptyText = () => Loc.T("Main.EmptyStart");

    public FolderTree Tree => _tree;

    public static string IconPath => System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "DupRemover.ico");

    public MainWindow()
    {
        InitializeComponent();
        Title = Loc.T("App.Title");
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1500, 950));
        SystemBackdrop = new MicaBackdrop();
        SetUpTitleBar();

        _tree.Post = a => DispatcherQueue.TryEnqueue(() => a());
        foreach (var r in DriveCatalog.GetSpecialFolders()) _tree.AddRoot(r);
        foreach (var r in DriveCatalog.GetDrives()) _tree.AddRoot(r);
        _tree.SelectionChanged += (_, _) => RefreshSources();

        MergeViewControl.CancelRequested += (_, _) => CloseMerge();
        MergeViewControl.MergeRequested += async (_, r) => await RunBaseMergeAsync(r);
        MergeViewControl.PreviewRequested += async (_, r) => await RunBasePreviewAsync(r);

        _progressTimer.Tick += (_, _) => UpdateProgress();
        _driveTimer.Tick += async (_, _) => await PollDrivesAsync();
        _driveTimer.Start();

        Loc.LanguageChanged += Loc_LanguageChanged;
        Closed += (_, _) => Loc.LanguageChanged -= Loc_LanguageChanged;
        RootGrid.Loaded += RootGrid_Loaded;

        ShowResults([], [], MatchProperties.None, initial: true);
        RefreshSources();
        UpdateLanguageButtons();
    }

    // ---------------------------------------------------------------- title bar, icon, language

    private void SetUpTitleBar()
    {
        try { AppWindow.SetIcon(IconPath); } catch { /* icon file missing: keep the default */ }
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        var tb = AppWindow.TitleBar;
        tb.PreferredHeightOption = TitleBarHeightOption.Tall;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppWindow.Changed += (_, _) => UpdateTitleBarInsets();
        RootGrid.Loaded += (_, _) => UpdateTitleBarInsets();
    }

    /// <summary>Keeps the language button clear of the minimize / maximize / close buttons.</summary>
    private void UpdateTitleBarInsets()
    {
        var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
        if (scale <= 0) scale = 1.0;
        RightInsetColumn.Width = new GridLength(AppWindow.TitleBar.RightInset / scale);
        LeftInsetColumn.Width = new GridLength(AppWindow.TitleBar.LeftInset / scale);
    }

    private void LangEnglish_Click(object sender, RoutedEventArgs e) => SetAppLanguage(AppLanguage.English);
    private void LangSpanish_Click(object sender, RoutedEventArgs e) => SetAppLanguage(AppLanguage.Spanish);

    private void SetAppLanguage(AppLanguage language)
    {
        if (Loc.Language != language)
        {
            Loc.SetLanguage(language);          // raises LanguageChanged → ApplyLanguage
            App.Settings.Language = Loc.Code(language);
            App.Settings.Save();                // if the folder isn't writable, the choice lasts for this run only
        }
        UpdateLanguageButtons();
    }

    private void UpdateLanguageButtons()
    {
        LangEnglish.IsChecked = Loc.Language == AppLanguage.English;
        LangSpanish.IsChecked = Loc.Language == AppLanguage.Spanish;
    }

    private void Loc_LanguageChanged(object? sender, EventArgs e) => ApplyLanguage();

    /// <summary>Re-applies every text after the language changed (scan results and the merge screen included).</summary>
    private void ApplyLanguage()
    {
        Title = Loc.T("App.Title");
        Tr.ApplyAll();
        UpdateLanguageButtons();
        _tree.RefreshRootNames([.. DriveCatalog.GetSpecialFolders(), .. DriveCatalog.GetDrives()]);
        RefreshSources();

        foreach (var g in _groups) g.RefreshHeader();
        ResultsList.ItemsSource = new CollectionViewSource { IsSourceGrouped = true, Source = _groups }.View;
        SkippedList.ItemsSource = null;
        SkippedList.ItemsSource = _skipped;
        ResultsEmptyText.Text = _emptyText();
        StatusText.Text = _statusText();
        if (_scanning && _scanCts?.IsCancellationRequested == true) PhaseText.Text = Loc.T("Scan.Cancelling");
        else UpdateProgress();
        RefreshResultCounts();
        MergeViewControl.ApplyLanguage();
    }

    // ---------------------------------------------------------------- desktop shortcut (asked on start-up)

    private async void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (_shortcutOffered) return;
        _shortcutOffered = true;
        await Task.Delay(300);   // let the window finish its first layout
        try { await OfferDesktopShortcutAsync(); }
        catch (Exception ex) { Debug.WriteLine("Desktop shortcut offer failed: " + ex); }   // never block start-up over it
    }

    /// <summary>Asks whether to put a shortcut to this exe on the desktop, until the user says Yes or ticks "Don't ask again".</summary>
    private async Task OfferDesktopShortcutAsync()
    {
        if (App.Settings.ShortcutDontAsk) return;
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        string? existing = await Task.Run(() => Shortcut.FindShortcutTo(exe, Shortcut.DesktopFolders()));
        if (existing != null) return;   // there's already one pointing to this exe

        var dontAsk = new CheckBox { Content = Loc.T("Shortcut.DontAsk") };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = Loc.T("Shortcut.Question"), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock
        {
            Text = Loc.F("Shortcut.PointsTo", exe), TextWrapping = TextWrapping.Wrap, FontSize = 12, IsTextSelectionEnabled = true,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        });
        panel.Children.Add(dontAsk);
        var dlg = NewDialog(Loc.T("Shortcut.Title"), panel);
        dlg.PrimaryButtonText = Loc.T("Shortcut.Create");
        dlg.CloseButtonText = Loc.T("Shortcut.NotNow");
        dlg.DefaultButton = ContentDialogButton.Primary;
        var answer = await dlg.ShowAsync();

        if (answer == ContentDialogResult.Primary)
        {
            try
            {
                string name = Loc.T("App.Title"), description = Loc.T("Shortcut.Description");
                await Task.Run(() => Shortcut.CreateOnDesktop(exe, name, description));
                App.Settings.ShortcutDontAsk = true;
                App.Settings.Save();
            }
            catch (Exception ex)
            {
                await ShowMessageAsync(Loc.T("Shortcut.Failed"), ex.Message);
            }
        }
        else if (dontAsk.IsChecked == true)
        {
            App.Settings.ShortcutDontAsk = true;
            App.Settings.Save();
        }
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
        SourcesHeader.Text = Loc.F("Main.Sources", sources.Count);
        SourcesList.ItemsSource = sources.Select(s => s.Exclusions.Count == 0
            ? s.Root
            : Loc.F("Main.SourceExcluded", s.Root, s.Exclusions.Count)).ToList();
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
            error = Loc.T("Scan.MaxBelowMin");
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

    private void SetStatus(Func<string> text) { _statusText = text; StatusText.Text = text(); }
    private void SetEmpty(Func<string> text) { _emptyText = text; ResultsEmptyText.Text = text(); }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        var options = BuildOptions(out var error);
        if (options == null)
        {
            await ShowMessageAsync(Loc.T("Scan.CantStart"), error!);
            return;
        }

        ShowResults([], [], MatchProperties.None, initial: true);
        _scanning = true;
        _scanCts = new CancellationTokenSource();
        _progress = new ScanProgress();
        SetStatus(() => "");
        ProgressPanel.Visibility = Visibility.Visible;
        CancelButton.Visibility = Visibility.Visible;
        CancelButton.IsEnabled = true;
        SetEmpty(() => Loc.T("Scan.Scanning"));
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
                int compared = result.FilesCompared;
                SetStatus(() => Loc.F("Scan.Completed", compared));
                break;
            case ScanOutcome.Cancelled:
                SetEmpty(() => Loc.T("Scan.CancelledEmpty"));
                SetStatus(() => Loc.T("Scan.Cancelled"));
                break;
            default:
                SetEmpty(() => Loc.T("Scan.FailedEmpty"));
                SetStatus(() => Loc.T("Scan.Failed"));
                await ShowMessageAsync(Loc.T("Scan.FailedTitle"), failure ?? Loc.T("Common.UnknownError"));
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
        PhaseText.Text = Loc.T("Scan.Cancelling");
    }

    private void UpdateProgress()
    {
        var p = _progress;
        if (p == null || _scanCts?.IsCancellationRequested == true) return;
        switch (p.Phase)
        {
            case ScanPhase.Listing:
                ScanProgressBar.IsIndeterminate = true;
                PhaseText.Text = Loc.F("Scan.Listing", p.FilesFound);
                break;
            case ScanPhase.CheckingFiles:
                ScanProgressBar.IsIndeterminate = false;
                ScanProgressBar.Value = p.Total == 0 ? 0 : 100.0 * p.Processed / p.Total;
                PhaseText.Text = Loc.F("Scan.Checking", p.Processed, p.Total);
                break;
            case ScanPhase.Hashing:
                ScanProgressBar.IsIndeterminate = false;
                ScanProgressBar.Value = p.Total == 0 ? 0 : 100.0 * p.Processed / p.Total;
                PhaseText.Text = Loc.F("Scan.Hashing", SizeFormat.Format(p.Processed), SizeFormat.Format(p.Total));
                break;
            default:
                ScanProgressBar.IsIndeterminate = true;
                PhaseText.Text = Loc.T("Scan.Grouping");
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
        SetEmpty(initial ? () => Loc.T("Main.EmptyStart") : () => Loc.T("Main.NoDuplicates"));
        RefreshResultCounts();
    }

    private void RefreshResultCounts()
    {
        ResultsEmptyText.Visibility = _groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DuplicatesTab.Text = Loc.F("Main.DuplicatesTab", _groups.Count);
        SkippedTab.Text = Loc.F("Main.SkippedTab", _skipped.Count);
        int files = _groups.Sum(g => g.Count);
        long wasted = _groups.Sum(g => g.Group.WastedSize);
        SummaryText.Text = _groups.Count == 0 ? "" : Loc.F("Main.Summary", _groups.Count, files, SizeFormat.Format(wasted));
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
        catch (Exception ex) { _ = ShowMessageAsync(Loc.T("Main.CantOpenFolder"), ex.Message); }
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
            await ShowMessageAsync(Loc.T("Merge.BlockedTitle"), Loc.F("Merge.BlockedText", AppFolder.Path, writeError));
            return;
        }

        var merger = new BaseMerger(new ShellFileRemover(WinRT.Interop.WindowNative.GetWindowHandle(this)), new RecycleBinInfo());

        // Check every file of the other folders against BASE (SHA-1), unless a still-valid Preview already did.
        // (Execute re-checks every file right before moving or deleting it, so a slightly old preview is safe.)
        var plan = request.Preview ?? await AnalyzeForBaseAsync(merger, request);
        if (plan == null) return;   // cancelled or failed

        if (plan.Count(BaseAction.DeleteRedundant) == 0 && plan.Count(BaseAction.MoveIn) == 0)
        {
            await ShowMessageAsync(Loc.T("Merge.NothingTitle"), Loc.T(plan.Items.Count == 0 ? "Merge.NoFiles" : "Merge.AllLeft"));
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
        var report = await RunWithProgressAsync(Loc.T("Merge.Running"),
            (progress, ct) => merger.Execute(plan, approvedPermanent, logPath, progress, ct),
            Loc.T("Merge.FailedTitle"), logPath);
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
        var text = Loc.F("Merge.Summary", report.Moved.Count, report.Deleted.Count, recycled, report.Deleted.Count - recycled,
                         report.Skipped.Count, report.Failed.Count, report.RemovedFolders.Count) + "\n";
        if (report.KeptFolders.Count > 0)
            text += "\n" + Loc.T("Merge.KeptFolders") + "\n" + string.Join("\n", report.KeptFolders.Select(k => $"  {k.Path}  ({k.Reason})")) + "\n";
        text += "\n" + Loc.F("Common.Log", report.LogPath);
        if (report.Cancelled) text = Loc.T("Merge.CancelledNote") + "\n\n" + text;
        var done = NewDialog(Loc.T(report.Cancelled ? "Merge.CancelledTitle" : "Merge.FinishedTitle"), text);
        done.PrimaryButtonText = Loc.T("Merge.OpenLog");
        done.CloseButtonText = Loc.T("Common.OK");
        done.DefaultButton = ContentDialogButton.Close;
        if (await done.ShowAsync() == ContentDialogResult.Primary)
        {
            try { Process.Start(new ProcessStartInfo(report.LogPath) { UseShellExecute = true }); } catch { }
        }
    }

    private Task<BaseMergePlan?> AnalyzeForBaseAsync(BaseMerger merger, BaseMergeRequest request) =>
        RunWithProgressAsync(Loc.T("Merge.Comparing"),
            (progress, ct) => merger.Analyze(request.Base, request.Folders, request.SkippedFiles, progress, ct),
            Loc.T("Merge.CompareFailed"), null);

    /// <summary>Preview button: compare with BASE without changing anything, then show the counts in the diagram.</summary>
    private async Task RunBasePreviewAsync(BaseMergeRequest request)
    {
        var merger = new BaseMerger(new ShellFileRemover(WinRT.Interop.WindowNative.GetWindowHandle(this)), new RecycleBinInfo());
        var plan = await AnalyzeForBaseAsync(merger, request);
        if (plan != null) MergeViewControl.SetPreview(plan);
    }

    private async Task<bool> ConfirmBaseMergeAsync(BaseMergePlan plan)
    {
        var strong = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = Loc.F("Confirm.Base", plan.Base) + "\n\n" + Loc.T("Confirm.Folders") + "\n" +
                   string.Join("\n", plan.Folders.Select(f => "  " + f)),
        });
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = Loc.F("Confirm.Delete", plan.Count(BaseAction.DeleteRedundant), SizeFormat.Format(plan.Bytes(BaseAction.DeleteRedundant))) + "\n" +
                   Loc.F("Confirm.Move", plan.Count(BaseAction.MoveIn), SizeFormat.Format(plan.Bytes(BaseAction.MoveIn))) +
                   (plan.RenamedCount > 0 ? "\n" + Loc.F("Confirm.RenamedCount", plan.RenamedCount) : "") +
                   "\n" + Loc.F("Confirm.Left", plan.Count(BaseAction.Skip)),
        });
        var renamed = plan.Items.Where(i => i.Action == BaseAction.MoveIn && i.Renamed).ToList();
        if (renamed.Count > 0)
        {
            panel.Children.Add(new TextBlock { Text = Loc.T("Confirm.RenamedList"), Style = strong });
            panel.Children.Add(new ListView
            {
                MaxHeight = 140, SelectionMode = ListViewSelectionMode.None,
                ItemsSource = renamed.Select(i => $"{i.Source}  →  {i.Target}").ToList(),
            });
        }
        var left = plan.Items.Where(i => i.Action == BaseAction.Skip).ToList();
        if (left.Count > 0)
        {
            panel.Children.Add(new TextBlock { Text = Loc.T("Confirm.LeftList"), Style = strong });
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
                Title = Loc.F("Confirm.PermanentTitle", plan.Permanent.Count),
                Message = Loc.T("Confirm.PermanentText"),
            });
        }
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            Text = Loc.T("Confirm.Safety"),
        });
        var dlg = NewDialog(Loc.T("Confirm.Title"), new ScrollViewer { Content = panel, MaxHeight = 540 });
        dlg.PrimaryButtonText = Loc.T("Confirm.Merge");
        dlg.CloseButtonText = Loc.T("Common.Cancel");
        dlg.DefaultButton = ContentDialogButton.Close;
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task<ContentDialogResult> ConfirmPermanentAsync(IReadOnlyList<PermanentItem> items)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = Loc.F("Permanent.Text", items.Count, SizeFormat.Format(items.Sum(i => i.Size))),
        });
        var list = new ListView { MaxHeight = 220, SelectionMode = ListViewSelectionMode.None };
        list.ItemsSource = items.Select(i => $"{i.Path}  —  {i.Reason}").ToList();
        panel.Children.Add(list);
        var dlg = NewDialog(Loc.T("Permanent.Title"), panel);
        dlg.PrimaryButtonText = Loc.T("Permanent.Delete");
        dlg.SecondaryButtonText = Loc.T("Permanent.Skip");
        dlg.CloseButtonText = Loc.T("Permanent.CancelMerge");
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
        dlg.CloseButtonText = Loc.T("Common.Cancel");
        dlg.CloseButtonClick += (_, _) => cts.Cancel();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            if (progress.Total > 0)
            {
                bar.IsIndeterminate = false;
                bar.Value = 100.0 * progress.Done / progress.Total;
                countText.Text = Loc.F("Progress.OfTotal", progress.Done, progress.Total);
            }
            else countText.Text = progress.Done > 0 ? Loc.F("Progress.Files", progress.Done) : "";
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
            await ShowMessageAsync(errorTitle, error.Message + (logPath != null ? "\n\n" + Loc.F("Common.Log", logPath) : ""));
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
        t.CurrentCulture = Loc.Culture;
        t.CurrentUICulture = Loc.Culture;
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
        dlg.CloseButtonText = Loc.T("Common.OK");
        await dlg.ShowAsync();
    }
}
