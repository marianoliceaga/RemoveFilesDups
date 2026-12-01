using System.Collections.ObjectModel;
using DupRemover.Core;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace DupRemover.App;

/// <param name="Preview">The plan from the last Preview, if it still matches BASE, folders and skips.</param>
public sealed record BaseMergeRequest(string Base, IReadOnlyList<string> Folders, ISet<string> SkippedFiles, BaseMergePlan? Preview = null);

public sealed partial class MergeView : UserControl
{
    private List<BaseGroupViewModel> _groups = [];
    private readonly ObservableCollection<OtherFolderViewModel> _folders = [];
    private readonly Dictionary<string, int> _orderByPath = new(StringComparer.OrdinalIgnoreCase);
    private int _nextOrder;
    private WindowId _windowId;
    private string? _base;
    private IReadOnlyList<NumberedFolder> _columns = [];
    private BaseMergePlan? _preview;
    private string? _previewKey;
    private DateTime _previewTime;

    public event EventHandler? CancelRequested;
    public event EventHandler<BaseMergeRequest>? PreviewRequested;
    public event EventHandler<BaseMergeRequest>? MergeRequested;

    public MergeView()
    {
        InitializeComponent();
        FoldersList.ItemsSource = _folders;
        BaseBadge.Background = Ui.BadgeFill(true);
        BaseBadge.BorderBrush = Ui.BadgeStroke(true);
        BaseBadgeText.Foreground = Ui.BadgeText(true);
        LegendBase.Fill = Ui.CellFill(CellKind.Base);
        LegendOther.Fill = Ui.CellFill(CellKind.Other);
        LegendLeft.Stroke = Ui.CellStroke(CellKind.OtherLeftInPlace);
    }

    /// <summary>Shows the groups; keeps BASE, the folder list (and its order) from the last time.</summary>
    public void Initialize(IEnumerable<GroupViewModel> groups, WindowId windowId)
    {
        _windowId = windowId;
        foreach (var g in _groups) g.Changed -= Group_Changed;
        _groups = groups.Select(g => new BaseGroupViewModel(g)).ToList();
        foreach (var g in _groups) g.Changed += Group_Changed;
        GroupsList.ItemsSource = _groups;
        _preview = null;
        RebuildFolders();
    }

    private void Group_Changed(object? s, EventArgs e) => Refresh();

    /// <summary>Re-applies the texts built in code (errors, matrix, diagram, footer) after a language change.</summary>
    public void ApplyLanguage()
    {
        var text = BaseBox.Text.Trim();
        BaseErrorText.Text = text.Length == 0 ? "" : BaseMerger.ValidateBase(text) ?? "";
        foreach (var g in _groups) g.RefreshHeader();
        Refresh();
    }

    // ------------------------------------------------------------------ BASE

    private void BaseBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var text = BaseBox.Text.Trim();
        var error = text.Length == 0 ? null : BaseMerger.ValidateBase(text);
        BaseErrorText.Text = error ?? "";
        _base = text.Length > 0 && error == null ? PathUtil.Normalize(text) : null;
        RebuildFolders();
    }

    private async void BrowseBase_Click(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync() is string p) BaseBox.Text = p;
    }

    // ------------------------------------------------------------------ folders (numbered 2..N in the order added)

    private int OrderFor(string path)
    {
        if (!_orderByPath.TryGetValue(path, out var o)) _orderByPath[path] = o = ++_nextOrder;
        return o;
    }

    /// <summary>Suggestions for the current BASE plus the folders added by hand, in the order they were added.</summary>
    private void RebuildFolders()
    {
        var keep = _folders.Where(f => f.IsManual).ToList();
        var unticked = new HashSet<string>(_folders.Where(f => !f.Include).Select(f => f.Path), PathUtil.Comparer);
        foreach (var f in _folders) f.Changed -= Folder_Changed;
        var list = new List<OtherFolderViewModel>(keep);
        if (_base != null)
        {
            foreach (var p in BaseMerger.SuggestFolders(_base, _groups.Select(g => g.Paths.ToList())))
            {
                if (list.Any(f => f.Path.Equals(p, StringComparison.OrdinalIgnoreCase))) continue;
                list.Add(new OtherFolderViewModel(p, isManual: false, OrderFor(p)) { Include = !unticked.Contains(p) });
            }
        }
        _folders.Clear();
        foreach (var f in list.OrderBy(f => f.Order)) { f.Changed += Folder_Changed; _folders.Add(f); }
        Refresh();
    }

    private void Folder_Changed(object? s, EventArgs e) => Refresh();

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync() is not string picked) return;
        var p = PathUtil.Normalize(picked);
        if (_folders.Any(f => f.Path.Equals(p, StringComparison.OrdinalIgnoreCase))) return;
        var vm = new OtherFolderViewModel(p, isManual: true, ++_nextOrder);   // added now → last number
        _orderByPath[p] = vm.Order;
        vm.Changed += Folder_Changed;
        _folders.Add(vm);
        Refresh();
    }

    private void UpLevel_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not OtherFolderViewModel vm) return;
        var parent = System.IO.Path.GetDirectoryName(vm.Path);
        if (!string.IsNullOrEmpty(parent)) vm.Path = parent;   // keeps its place in the order
    }

    private void RemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not OtherFolderViewModel vm) return;
        vm.Changed -= Folder_Changed;
        _folders.Remove(vm);
        Refresh();
    }

    private async Task<string?> PickFolderAsync()
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(_windowId);
        var result = await picker.PickSingleFolderAsync();
        return result?.Path;
    }

    // ------------------------------------------------------------------ refresh: validation, numbers, matrix, diagram

    private bool _refreshing;

    private void Refresh()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            // Drop folders that sit inside another ticked folder of the list.
            foreach (var f in _folders.ToList())
            {
                var outer = _folders.FirstOrDefault(o => !ReferenceEquals(o, f) && o.Include && PathUtil.IsSameOrUnder(f.Path, o.Path));
                if (outer != null) { f.Changed -= Folder_Changed; _folders.Remove(f); }
            }
            foreach (var f in _folders)
                f.Error = _base == null ? Loc.T("Merge.ChooseBaseFirst") : BaseMerger.ValidateFolder(_base, f.Path);

            // BASE is 1; ticked, valid folders get 2..N in the order they were added; the rest get no number.
            int n = 2;
            foreach (var f in _folders.OrderBy(f => f.Order)) f.Number = f.IsUsable ? n++ : null;

            var cols = new List<NumberedFolder>();
            if (_base != null) cols.Add(new NumberedFolder(1, _base));
            cols.AddRange(_folders.Where(f => f.Number != null).OrderBy(f => f.Number).Select(f => new NumberedFolder(f.Number!.Value, f.Path)));
            _columns = cols;
            ColumnHeaders.ItemsSource = _columns;
            foreach (var g in _groups) g.SetColumns(_columns);
            MatrixGroupHeader.Text = Loc.F("Merge.GroupColumn", _groups.Count);

            if (_preview != null && CurrentKey() != _previewKey) _preview = null;
            DrawDiagram();
            UpdateFooter();
        }
        finally { _refreshing = false; }
    }

    private List<string> UsableFolders() => _folders.Where(f => f.IsUsable).OrderBy(f => f.Order).Select(f => f.Path).ToList();

    private HashSet<string> SkippedFiles() =>
        new(_groups.Where(g => g.Skip).SelectMany(g => g.Paths), PathUtil.Comparer);

    /// <summary>What a preview depends on: BASE, the merged folders, the skipped groups.</summary>
    private string CurrentKey() =>
        $"{_base}|{string.Join("|", UsableFolders())}|{string.Join(",", _groups.Select((g, i) => g.Skip ? i : -1).Where(i => i >= 0))}";

    private void UpdateFooter()
    {
        FoldersEmptyText.Visibility = _folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int usable = _folders.Count(f => f.IsUsable);
        int skipped = _groups.Count(g => g.Skip);
        FooterText.Text = _base == null
            ? Loc.T("Base.Choose")
            : Loc.F("Merge.Footer", usable, _groups.Count, skipped);
        MergeButton.IsEnabled = _base != null && usable > 0;
        PreviewButton.IsEnabled = MergeButton.IsEnabled;
        PreviewStateText.Text = _preview != null
            ? Loc.F("Merge.PreviewFrom", _previewTime)
            : Loc.T("Merge.PreviewHint");
    }

    // ------------------------------------------------------------------ A: flow diagram

    private void DiagramCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5) DrawDiagram();
    }

    private void DrawDiagram()
    {
        var canvas = DiagramCanvas;
        canvas.Children.Clear();
        double w = canvas.ActualWidth;
        if (w < 200) return;

        if (_base == null)
        {
            canvas.Height = 60;
            canvas.Children.Add(Label(Loc.T("Merge.DiagramNoBase"), 0, 20, w, secondary: true));
            return;
        }

        var others = _columns.Where(c => !c.IsBase).ToList();
        double cardW = Math.Round(w * 0.34), gapX = w - 2 * cardW, cardH = 62, gapY = 10;
        double leftH = others.Count == 0 ? 0 : others.Count * (cardH + gapY) - gapY;
        double baseH = Math.Max(120, Math.Min(leftH, 160));
        double h = Math.Max(leftH, baseH) + 4;
        canvas.Height = h;
        double baseX = w - cardW, baseY = (h - baseH) / 2, leftTop = (h - leftH) / 2;

        // Per-folder counts: groups / duplicate files before Preview; new / already in / left after Preview.
        var stats = PreviewStats();

        for (int i = 0; i < others.Count; i++)
        {
            var c = others[i];
            double y = leftTop + i * (cardH + gapY);
            int files = _groups.SelectMany(g => g.Paths).Count(p => BaseGroupViewModel.NumberOf(p, _columns) == c.Number);
            int groups = _groups.Count(g => g.Paths.Any(p => BaseGroupViewModel.NumberOf(p, _columns) == c.Number));
            var card = Card(false, c.NumberText, c.Path, new[] { Loc.F("Merge.CardCounts", groups, files) }, cardW, cardH);
            Canvas.SetLeft(card, 0);
            Canvas.SetTop(card, y);
            canvas.Children.Add(card);

            var start = new Point(cardW, y + cardH / 2);
            var end = new Point(baseX - 1, baseY + baseH * (i + 1) / (others.Count + 1));
            canvas.Children.Add(Arrow(start, end));

            if (stats != null && stats.TryGetValue(c.Path, out var s))
            {
                var text = Loc.F("Merge.ArrowCounts", s.New, s.In) + (s.Left > 0 ? Loc.F("Merge.ArrowLeft", s.Left) : "");
                var midY = (start.Y + end.Y) / 2;
                canvas.Children.Add(Label(text, cardW + 6, midY - 18, gapX - 12, secondary: false, center: true));
            }
        }

        var baseLines = new List<string> { Loc.T("Merge.BaseKept") };
        if (_preview != null)
        {
            baseLines.Add(Loc.F("Merge.BaseMovedIn", _preview.Count(BaseAction.MoveIn)));
            if (_preview.RenamedCount > 0) baseLines.Add(Loc.F("Merge.BaseRenamed", _preview.RenamedCount));
            baseLines.Add(Loc.F("Merge.BaseAlreadyIn", _preview.Count(BaseAction.DeleteRedundant)));
        }
        var baseCard = Card(true, "1", _base, baseLines, cardW, baseH, title: "BASE");
        Canvas.SetLeft(baseCard, baseX);
        Canvas.SetTop(baseCard, baseY);
        canvas.Children.Add(baseCard);

        if (others.Count == 0)
            canvas.Children.Add(Label(Loc.T("Merge.NoFoldersYet"), 0, h / 2 - 10, cardW, secondary: true));
    }

    private sealed record FolderStats(int New, int In, int Left);

    private Dictionary<string, FolderStats>? PreviewStats()
    {
        if (_preview == null) return null;
        var result = new Dictionary<string, FolderStats>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in _preview.Folders)
        {
            var items = _preview.Items.Where(i => PathUtil.IsSameOrUnder(i.Source, f)).ToList();
            result[f] = new FolderStats(items.Count(i => i.Action == BaseAction.MoveIn),
                                        items.Count(i => i.Action == BaseAction.DeleteRedundant),
                                        items.Count(i => i.Action == BaseAction.Skip));
        }
        return result;
    }

    private static Border Card(bool isBase, string number, string path, IReadOnlyList<string> lines, double width, double height, string? title = null)
    {
        var badge = new Border
        {
            Width = 22, Height = 22, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1),
            Background = Ui.BadgeFill(isBase), BorderBrush = Ui.BadgeStroke(isBase), VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = number, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Ui.BadgeText(isBase),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var text = new StackPanel { Spacing = 1 };
        var textBrush = Ui.BadgeText(isBase);
        if (title != null) text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Foreground = textBrush });
        text.Children.Add(new TextBlock
        {
            Text = path, FontSize = 12, Foreground = textBrush, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = title == null ? FontWeights.SemiBold : FontWeights.Normal,
        });
        foreach (var l in lines)
            text.Children.Add(new TextBlock { Text = l, FontSize = 12, Foreground = Ui.BadgeStroke(isBase), TextTrimming = TextTrimming.CharacterEllipsis });
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(badge);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var card = new Border
        {
            Width = width, Height = height, Padding = new Thickness(10, 8, 10, 8), CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1), Background = Ui.BadgeFill(isBase), BorderBrush = Ui.BadgeStroke(isBase), Child = grid,
        };
        ToolTipService.SetToolTip(card, path);
        return card;
    }

    private static UIElement Arrow(Point start, Point end)
    {
        var brush = new SolidColorBrush(Ui.PurpleDot);
        double dx = (end.X - start.X) / 2;
        var tip = new Point(end.X, end.Y);
        var lineEnd = new Point(end.X - 8, end.Y);
        var figure = new PathFigure { StartPoint = start };
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(start.X + dx, start.Y),
            Point2 = new Point(lineEnd.X - dx, lineEnd.Y),
            Point3 = lineEnd,
        });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        var panel = new Canvas();
        panel.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = geometry, Stroke = brush, StrokeThickness = 2 });
        panel.Children.Add(new Polygon
        {
            Fill = brush,
            Points = { new Point(tip.X - 9, tip.Y - 5), tip, new Point(tip.X - 9, tip.Y + 5) },
        });
        return panel;
    }

    private static TextBlock Label(string text, double x, double y, double width, bool secondary, bool center = false)
    {
        var tb = new TextBlock
        {
            Text = text, FontSize = 11, Width = Math.Max(10, width), TextWrapping = TextWrapping.Wrap,
            TextAlignment = center ? TextAlignment.Center : TextAlignment.Left,
            Foreground = (Brush)Application.Current.Resources[secondary ? "TextFillColorSecondaryBrush" : "TextFillColorPrimaryBrush"],
        };
        Canvas.SetLeft(tb, x);
        Canvas.SetTop(tb, y);
        return tb;
    }

    // ------------------------------------------------------------------ preview / merge

    private BaseMergeRequest? CurrentRequest() =>
        _base == null ? null : new BaseMergeRequest(_base, UsableFolders(), SkippedFiles(),
            _preview != null && CurrentKey() == _previewKey ? _preview : null);

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentRequest() is { } r) { _previewKey = CurrentKey(); PreviewRequested?.Invoke(this, r with { Preview = null }); }
    }

    /// <summary>Called by the window after a Preview; ignored if BASE, folders or skips changed meanwhile.</summary>
    public void SetPreview(BaseMergePlan plan)
    {
        if (CurrentKey() != _previewKey) return;
        _preview = plan;
        _previewTime = DateTime.Now;
        DrawDiagram();
        UpdateFooter();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke(this, EventArgs.Empty);

    private void Merge_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentRequest() is { } r) MergeRequested?.Invoke(this, r);
    }
}
