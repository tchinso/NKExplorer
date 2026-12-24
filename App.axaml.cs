using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using NKExplorer.UI;

namespace NKExplorer;

/// <summary>Entry point for the Avalonia desktop application.</summary>
public partial class App : Application
{
    /// <summary>Set by smoke tests to avoid opening a real main window.</summary>
    internal static bool SkipMainWindow { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // The Windows shell integration needs an STA message loop. Avalonia's
        // classic desktop lifetime keeps the thread's apartment on Windows.
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && !SkipMainWindow)
        {
            string? initialPath = desktop.Args?.FirstOrDefault(argument => argument.Length > 0 && !argument.StartsWith('-'));
            desktop.MainWindow = new MainWindow(initialPath, Program.StartupSettingsStore, Program.StartupSettings);
        }
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime classic)
        {
            classic.ShutdownMode = ShutdownMode.OnLastWindowClose;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
