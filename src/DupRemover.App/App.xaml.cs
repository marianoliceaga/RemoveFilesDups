using DupRemover.Core;
using Microsoft.UI.Xaml;

namespace DupRemover.App;

public partial class App : Application
{
    private Window? _window;

    /// <summary>settings.json next to the exe (language, desktop-shortcut question).</summary>
    public static AppSettings Settings { get; private set; } = new();

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Settings = AppSettings.Load();
        // The saved choice wins; on first launch follow Windows' display language.
        Loc.SetLanguage(Loc.FromCode(Settings.Language) ?? Loc.FromWindows());
        _window = new MainWindow();
        _window.Activate();
    }
}
