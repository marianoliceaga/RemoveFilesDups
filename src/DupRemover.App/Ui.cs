using DupRemover.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace DupRemover.App;

/// <summary>Helpers used from x:Bind function bindings.</summary>
public static class Ui
{
    public static Visibility Vis(bool b) => b ? Visibility.Visible : Visibility.Collapsed;

    public static Windows.UI.Text.FontWeight SourceWeight(bool isSource) => isSource ? FontWeights.SemiBold : FontWeights.Normal;

    public static string NodeGlyph(NodeKind kind) => kind switch
    {
        NodeKind.SpecialFolder => "",   // pin
        NodeKind.FixedDrive => "",      // hard drive
        NodeKind.RemovableDrive => "",  // USB
        _ => "",                        // folder
    };

    // Folder colors: teal = BASE (#1), purple = other numbered folders.
    public static readonly Windows.UI.Color TealFill = Windows.UI.Color.FromArgb(255, 0xE1, 0xF5, 0xEE);
    public static readonly Windows.UI.Color TealStroke = Windows.UI.Color.FromArgb(255, 0x0F, 0x6E, 0x56);
    public static readonly Windows.UI.Color TealText = Windows.UI.Color.FromArgb(255, 0x08, 0x50, 0x41);
    public static readonly Windows.UI.Color TealDot = Windows.UI.Color.FromArgb(255, 0x1D, 0x9E, 0x75);
    public static readonly Windows.UI.Color PurpleFill = Windows.UI.Color.FromArgb(255, 0xEE, 0xED, 0xFE);
    public static readonly Windows.UI.Color PurpleStroke = Windows.UI.Color.FromArgb(255, 0x53, 0x4A, 0xB7);
    public static readonly Windows.UI.Color PurpleText = Windows.UI.Color.FromArgb(255, 0x3C, 0x34, 0x89);
    public static readonly Windows.UI.Color PurpleDot = Windows.UI.Color.FromArgb(255, 0x7F, 0x77, 0xDD);

    public static Brush OtherFill => BadgeFill(false);
    public static Brush OtherStroke => BadgeStroke(false);
    public static Brush OtherText => BadgeText(false);

    public static Brush BadgeFill(bool isBase) => new SolidColorBrush(isBase ? TealFill : PurpleFill);
    public static Brush BadgeStroke(bool isBase) => new SolidColorBrush(isBase ? TealStroke : PurpleStroke);
    public static Brush BadgeText(bool isBase) => new SolidColorBrush(isBase ? TealText : PurpleText);

    public static Brush CellFill(CellKind k) => k switch
    {
        CellKind.Base => new SolidColorBrush(TealDot),
        CellKind.Other => new SolidColorBrush(PurpleDot),
        _ => new SolidColorBrush(Microsoft.UI.Colors.Transparent),
    };

    public static Brush CellStroke(CellKind k) => k switch
    {
        CellKind.Base => new SolidColorBrush(TealDot),
        CellKind.Other or CellKind.OtherLeftInPlace => new SolidColorBrush(PurpleDot),
        _ => new SolidColorBrush(Microsoft.UI.Colors.Transparent),
    };

    public static Visibility DotVis(CellKind k) => k == CellKind.None ? Visibility.Collapsed : Visibility.Visible;
    public static Visibility DashVis(CellKind k) => k == CellKind.None ? Visibility.Visible : Visibility.Collapsed;
}
