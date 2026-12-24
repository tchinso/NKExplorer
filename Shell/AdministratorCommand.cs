using System.Runtime.InteropServices;

namespace NKExplorer.Shell;

/// <summary>
/// Internal command surface shared with Setup and the desktop shortcut. Commands
/// are matched exactly and accept no extra arguments, so no caller can redirect
/// the elevated task to another executable or argument list.
/// </summary>
internal static class AdministratorCommand
{
    internal const string RegisterArgument = "--nk-register-admin-task";
    internal const string UnregisterArgument = "--nk-unregister-admin-tasks";
    internal const string CreateShortcutArgument = "--nk-create-admin-shortcut";
    internal const string RunArgument = "--nk-run-admin-task";
    internal const string ScheduledAdminArgument = AdministratorTaskSpec.ScheduledAdminArgument;

    // Exit codes shared with installer/NKExplorer.iss messages.
    internal const int Success = 0;
    internal const int UsageError = 2;
    internal const int NotInstalled = 3;
    internal const int NotElevated = 4;
    internal const int Conflict = 5;
    internal const int Failed = 6;
    internal const int WrongInteractiveUser = 7;

    internal static bool IsScheduledAdmin(string[] args) =>
        args.Length > 0 && string.Equals(args[0], ScheduledAdminArgument, StringComparison.Ordinal);

    /// <summary>True when the scheduled task body may start: exact argument, installed copy, real admin token.</summary>
    internal static bool CanRunScheduledAdmin(string[] args, out int exitCode, InstallationInfo? installation = null,
        Func<bool>? isElevated = null)
    {
        exitCode = Success;
        if (args.Length != 1 || !string.Equals(args[0], ScheduledAdminArgument, StringComparison.Ordinal))
        {
            exitCode = UsageError;
            return false;
        }
        installation ??= InstallationInfo.Detect();
        if (!installation.IsInstalled)
        {
            exitCode = NotInstalled;
            return false;
        }
        if (!(isElevated?.Invoke() ?? AdministratorLaunch.IsCurrentProcessElevated()))
        {
            exitCode = NotElevated;
            return false;
        }
        return true;
    }

    /// <summary>
    /// Handles Setup maintenance, shortcut creation and task launch commands before
    /// any settings are read or any window is created. Returns false for normal
    /// application launches.
    /// </summary>
    internal static bool TryHandle(string[] args, out int exitCode, InstallationInfo? installation = null,
        IAdministratorTaskService? taskService = null, IAdministratorShortcutService? shortcutService = null,
        Action<string>? showError = null, Func<bool>? isElevated = null)
    {
        exitCode = Success;
        if (args.Length == 0) return false;
        string command = args[0];
        if (command is not (RegisterArgument or UnregisterArgument or CreateShortcutArgument or RunArgument)) return false;
        if (args.Length != 1)
        {
            exitCode = UsageError;
            return true;
        }

        installation ??= InstallationInfo.Detect();
        taskService ??= new WindowsAdministratorTaskService();
        shortcutService ??= new DesktopAdministratorShortcut(installation, taskService);
        showError ??= ShowErrorOnce;
        exitCode = command switch
        {
            RegisterArgument => Register(installation, taskService, isElevated),
            UnregisterArgument => Unregister(installation, taskService, shortcutService, isElevated),
            CreateShortcutArgument => CreateShortcut(installation, shortcutService),
            RunArgument => Run(installation, taskService, showError),
            _ => UsageError
        };
        return true;
    }

    private static int Register(InstallationInfo installation, IAdministratorTaskService tasks, Func<bool>? isElevated)
    {
        if (!installation.IsInstalled) return NotInstalled;
        if (!(isElevated?.Invoke() ?? AdministratorLaunch.IsCurrentProcessElevated())) return NotElevated;
        // Installing with another administrator's credentials or a non-interactive
        // session must not leave a task that the signed-in user cannot use.
        if (!installation.MatchesInteractiveSession) return WrongInteractiveUser;
        AdministratorTaskResult result = tasks.Register(AdministratorTaskSpec.ForInstallation(installation));
        return result.Success ? Success : Normalize(result.ExitCode);
    }

    private static int Unregister(InstallationInfo installation, IAdministratorTaskService tasks,
        IAdministratorShortcutService shortcuts, Func<bool>? isElevated)
    {
        if (!installation.IsInstalled) return NotInstalled;
        if (!(isElevated?.Invoke() ?? AdministratorLaunch.IsCurrentProcessElevated())) return NotElevated;
        AdministratorTaskResult result = tasks.Unregister(AdministratorTaskSpec.ForInstallation(installation));
        if (!result.Success) return Normalize(result.ExitCode);
        AdministratorShortcutResult link = shortcuts.Remove();
        return link.Outcome is AdministratorShortcutOutcome.Removed or AdministratorShortcutOutcome.NotFound
            ? Success : link.Outcome == AdministratorShortcutOutcome.Conflict ? Conflict : Failed;
    }

    private static int CreateShortcut(InstallationInfo installation, IAdministratorShortcutService shortcuts)
    {
        if (!installation.IsInstalled) return NotInstalled;
        AdministratorShortcutResult result = shortcuts.Create();
        return result.Outcome switch
        {
            AdministratorShortcutOutcome.Created or AdministratorShortcutOutcome.AlreadyExists => Success,
            AdministratorShortcutOutcome.Conflict => Conflict,
            _ => Failed
        };
    }

    private static int Run(InstallationInfo installation, IAdministratorTaskService tasks, Action<string> showError)
    {
        if (!installation.IsInstalled)
        {
            showError(installation.Problem ?? InstallationInfo.StandaloneMessage);
            return NotInstalled;
        }
        AdministratorTaskResult result = tasks.Run(AdministratorTaskSpec.ForInstallation(installation));
        if (result.Success) return Success;
        showError(result.Message);
        return Normalize(result.ExitCode);
    }

    private static int Normalize(int exitCode) => exitCode == 0 ? Failed : exitCode;

    private static void ShowErrorOnce(string message)
    {
        System.Windows.Forms.MessageBox.Show(message, "NKExplorer",
            System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Warning);
    }
}
