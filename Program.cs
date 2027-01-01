using Avalonia;
using Avalonia.Logging;
using Avalonia.Threading;
using NKExplorer.Configuration;
using NKExplorer.Diagnostics;
using NKExplorer.FileOperations;
using NKExplorer.Shell;

namespace NKExplorer;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (DiagnosticMonitor.IsInvocation(args))
        {
            Environment.ExitCode = DiagnosticMonitor.Run(args);
            return;
        }

        if (ShellMenuHost.IsInvocation(args))
        {
            DebugLog.InitializeWorker("Shell menu worker");
            try { Environment.ExitCode = ShellMenuHost.Run(); }
            finally { DebugLog.Shutdown(); }
            return;
        }

        // The copy/move worker is an internal mode of this same executable.
        // It must run before settings, elevation or Avalonia are initialized.
        if (TransferWorker.IsWorkerInvocation(args))
        {
            DebugLog.InitializeWorker();
            DiagnosticMonitor.Enable();
            try { Environment.ExitCode = TransferWorker.Run(); }
            catch (Exception exception)
            {
                DebugLog.Exception("worker", "Transfer worker terminated unexpectedly.", exception);
                throw;
            }
            finally { DebugLog.Shutdown(); }
            return;
        }

        // Retired --nk-* helpers must never fall through to a normal window.
        if (IsUnsupportedInternalCommand(args))
        {
            Environment.ExitCode = 2;
            return;
        }

        StartupDecision startup = PrepareStartup(args);
        if (!startup.ShouldContinue) return;
        DebugLog.InitializeMain(StartupSettings?.EnableDebugLogging == true);
        DiagnosticMonitor.Enable();
        Dispatcher.UIThread.UnhandledException += (_, eventArgs) =>
            DebugLog.Exception("ui-unhandled", "An Avalonia dispatcher callback failed.", eventArgs.Exception);
        try
        {
            DebugLog.Event("startup", "Starting NKExplorer.");
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(startup.Arguments);
        }
        catch (Exception exception)
        {
            DebugLog.Exception("startup", "Application terminated unexpectedly.", exception);
            throw;
        }
        finally { DebugLog.Shutdown(); }
    }

    /// <summary>True for retired internal arguments; only the elevation child marker is still accepted.</summary>
    internal static bool IsUnsupportedInternalCommand(string[] args) =>
        args.Length > 0 && args[0].StartsWith("--nk-", StringComparison.Ordinal) &&
        !string.Equals(args[0], AdministratorLaunch.ElevationMarker, StringComparison.Ordinal);

    internal static SettingsStore? StartupSettingsStore { get; private set; }
    internal static UserSettings? StartupSettings { get; private set; }

    /// <summary>
    /// Reads the persisted preference before any window exists so "always run as
    /// administrator" takes effect on the next normal launch.
    /// </summary>
    internal static StartupDecision PrepareStartup(string[] args)
    {
        bool alwaysRunAsAdministrator;
        StartupSettingsStore = null;
        StartupSettings = null;
        try
        {
            var store = new SettingsStore();
            UserSettings loaded = store.Load();
            StartupSettingsStore = store;
            StartupSettings = loaded;
            alwaysRunAsAdministrator = loaded.AlwaysRunAsAdministrator;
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
            .LogToDelegate(message =>
            {
                DiagnosticObservers.WritePlatformTrace(message);
                DebugLog.Event("avalonia", message);
            }, _ => DebugLog.IsEnabled ? LogEventLevel.Debug : LogEventLevel.Warning);
}
