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

    public static Brush StatusBrush(MergeStatus s) => (Brush)Application.Current.Resources[s switch
    {
        MergeStatus.Flagged or MergeStatus.NeedsPick => "SystemFillColorCriticalBrush",
        MergeStatus.Keep => "SystemFillColorSuccessBrush",
        _ => "TextFillColorSecondaryBrush",
    }];
}
