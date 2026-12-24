using Avalonia;
using NKExplorer.Configuration;
using NKExplorer.Shell;

namespace NKExplorer;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        StartupDecision startup = PrepareStartup(args);
        if (!startup.ShouldContinue) return;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(startup.Arguments);
    }

    /// <summary>
    /// Reads the persisted preference before any window exists so "always run as
    /// administrator" takes effect on the next normal launch.
    /// </summary>
    internal static StartupDecision PrepareStartup(string[] args)
    {
        bool alwaysRunAsAdministrator;
        try
        {
            alwaysRunAsAdministrator = new SettingsStore().Load().AlwaysRunAsAdministrator;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            alwaysRunAsAdministrator = false;
        }

        StartupDecision decision = AdministratorLaunch.PrepareStartup(args, alwaysRunAsAdministrator);
        if (decision.Elevation is { Outcome: ElevationOutcome.Declined or ElevationOutcome.Failed } notice &&
            !string.IsNullOrEmpty(notice.Message))
        {
            // The settings file might be unavailable, so a native message box is the
            // only reliable notice before the Avalonia lifetime starts.
            System.Windows.Forms.MessageBox.Show(notice.Message, "NKExplorer",
                System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Information);
        }
        return decision;
    }

    /// <summary>Configures Avalonia exactly the way the desktop lifetime needs it.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
