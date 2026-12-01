using DupRemover.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DupRemover.App;

/// <summary>
/// Translated texts in XAML that follow language changes live:
/// <c>local:Tr.Text="Key"</c> (TextBlock, SelectorBarItem, MenuFlyoutItem), <c>local:Tr.Content</c> (buttons, check boxes),
/// <c>local:Tr.Placeholder</c> (TextBox, NumberBox) and <c>local:Tr.Tip</c> (tooltip + accessible name).
/// </summary>
public static class Tr
{
    public static readonly DependencyProperty TextProperty = Register("Text");
    public static readonly DependencyProperty ContentProperty = Register("Content");
    public static readonly DependencyProperty PlaceholderProperty = Register("Placeholder");
    public static readonly DependencyProperty TipProperty = Register("Tip");

    public static string? GetText(DependencyObject o) => (string?)o.GetValue(TextProperty);
    public static void SetText(DependencyObject o, string? v) => o.SetValue(TextProperty, v);
    public static string? GetContent(DependencyObject o) => (string?)o.GetValue(ContentProperty);
    public static void SetContent(DependencyObject o, string? v) => o.SetValue(ContentProperty, v);
    public static string? GetPlaceholder(DependencyObject o) => (string?)o.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject o, string? v) => o.SetValue(PlaceholderProperty, v);
    public static string? GetTip(DependencyObject o) => (string?)o.GetValue(TipProperty);
    public static void SetTip(DependencyObject o, string? v) => o.SetValue(TipProperty, v);

    private static readonly List<WeakReference<DependencyObject>> Elements = [];

    private static DependencyProperty Register(string name) =>
        DependencyProperty.RegisterAttached(name, typeof(string), typeof(Tr), new PropertyMetadata(null, OnChanged));

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue == null)
        {
            if (Elements.Count % 256 == 255) Elements.RemoveAll(w => !w.TryGetTarget(out _));
            Elements.Add(new WeakReference<DependencyObject>(d));
        }
        Apply(d);
    }

    /// <summary>Re-applies every registered text (after the language changed).</summary>
    public static void ApplyAll()
    {
        Elements.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var w in Elements.ToList())
            if (w.TryGetTarget(out var d)) Apply(d);
    }

    private static void Apply(DependencyObject d)
    {
        if (GetText(d) is string t)
        {
            var s = Loc.T(t);
            switch (d)
            {
                case TextBlock tb: tb.Text = s; break;
                case SelectorBarItem si: si.Text = s; break;
                case MenuFlyoutItem mi: mi.Text = s; break;
            }
        }
        if (GetContent(d) is string c && d is ContentControl cc) cc.Content = Loc.T(c);
        if (GetPlaceholder(d) is string p)
        {
            switch (d)
            {
                case TextBox tb: tb.PlaceholderText = Loc.T(p); break;
                case NumberBox nb: nb.PlaceholderText = Loc.T(p); break;
            }
        }
        if (GetTip(d) is string tip)
        {
            ToolTipService.SetToolTip(d, Loc.T(tip));
            AutomationProperties.SetName(d, Loc.T(tip));
        }
    }
}
