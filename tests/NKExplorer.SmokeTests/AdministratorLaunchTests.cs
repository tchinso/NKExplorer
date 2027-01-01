using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NKExplorer.Configuration;
using NKExplorer.Shell;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;
using Button = Avalonia.Controls.Button;
using CheckBox = Avalonia.Controls.CheckBox;

namespace NKExplorer.SmokeTests;

/// <summary>Elevation decision, argument quoting and standard administrator-shortcut checks.</summary>
internal static class AdministratorLaunchTests
{
    internal static Task TestElevationDecision(string sandbox)
    {
        // Option off and the child marker never request elevation.
        StartupDecision off = AdministratorLaunch.PrepareStartup(["C:\\내 폴더\\a.txt"], alwaysRunAsAdministrator: false);
        Check(off.ShouldContinue && off.Elevation is null && off.Arguments.SequenceEqual(["C:\\내 폴더\\a.txt"]),
            "Starting without the preference changed the arguments or requested elevation.");
        StartupDecision child = AdministratorLaunch.PrepareStartup([AdministratorLaunch.ElevationMarker, @"C:\한글 경로"], alwaysRunAsAdministrator: true);
        Check(child.ShouldContinue && child.Elevation is null && child.Arguments.SequenceEqual([@"C:\한글 경로"]),
            "The relaunched child marker did not suppress a retry or was not stripped.");

        bool called = false;
        ElevationResult already = AdministratorLaunch.EnsureElevatedCore([], @"C:\Apps\NKExplorer.exe", false, null,
            _ => { called = true; return null; }, alreadyElevated: true);
        Check(already.Outcome == ElevationOutcome.ContinueNormally && !called,
            "An already elevated process was relaunched.");

        ProcessStartInfo? captured = null;
        ElevationResult started = AdministratorLaunch.EnsureElevatedCore([@"C:\내 폴더\보고서.txt", "say \"hi\"", @"C:\끝\"],
            @"C:\Apps\NKExplorer.exe", false, null, info => { captured = info; return null; });
        Check(started.Outcome == ElevationOutcome.ElevatedProcessStarted && captured is not null,
            "A successful elevation did not report that a child was started.");
        Check(captured!.UseShellExecute && captured.Verb == "runas" &&
            string.Equals(captured.FileName, @"C:\Apps\NKExplorer.exe", StringComparison.OrdinalIgnoreCase),
            "The elevated process did not use the standard runas shell launch.");
        Check(captured.Arguments.Contains("--nk-elevated-child", StringComparison.Ordinal) &&
            captured.Arguments.Contains("\"C:\\내 폴더\\보고서.txt\"", StringComparison.Ordinal),
            "Elevated arguments were not quoted and marked: " + captured.Arguments);

        ElevationResult declined = AdministratorLaunch.EnsureElevatedCore([], @"C:\Apps\NKExplorer.exe", false, null,
            _ => new Win32Exception(1223));
        Check(declined.Outcome == ElevationOutcome.Declined && declined.Message is not null &&
            declined.Message.Contains("일반 권한", StringComparison.Ordinal),
            "A cancelled consent prompt was not reported as continuing unelevated.");
        ElevationResult failed = AdministratorLaunch.EnsureElevatedCore([], @"C:\Apps\NKExplorer.exe", false, null,
            _ => new Win32Exception(5));
        Check(failed.Outcome == ElevationOutcome.Failed && failed.Message is not null &&
            failed.Message.Contains("일반 권한", StringComparison.Ordinal), "A failed elevation was not reported.");
        ElevationResult thrown = AdministratorLaunch.EnsureElevatedCore([], @"C:\Apps\NKExplorer.exe", false, null,
            _ => throw new InvalidOperationException("boom"));
        Check(thrown.Outcome == ElevationOutcome.Failed, "A throwing process start escaped the elevation decision.");
        ElevationResult missingAssembly = AdministratorLaunch.EnsureElevatedCore(["--flag"], @"C:\dotnet\dotnet.exe", true,
            null, _ => null);
        Check(missingAssembly.Outcome == ElevationOutcome.Failed,
            "A development launch without an entry assembly crashed instead of continuing unelevated.");

        string entryAssembly = typeof(AdministratorLaunchTests).Assembly.Location;
        ProcessStartInfo dotnetInfo = AdministratorLaunch.BuildStartInfo(["--path", @"C:\한글 폴더"],
            @"C:\dotnet\dotnet.exe", dotnetHost: true, entryAssembly);
        Check(dotnetInfo.Arguments.StartsWith(AdministratorLaunch.QuoteArgument(entryAssembly), StringComparison.Ordinal) &&
            dotnetInfo.Arguments.Contains("\"C:\\한글 폴더\"", StringComparison.Ordinal) &&
            dotnetInfo.Arguments.EndsWith(AdministratorLaunch.ElevationMarker, StringComparison.Ordinal),
            "A dotnet host relaunch did not keep the entry assembly, arguments and marker: " + dotnetInfo.Arguments);
        ProcessStartInfo exeInfo = AdministratorLaunch.BuildStartInfo(["C:\\plain"],
            @"C:\Apps\NKExplorer.exe", dotnetHost: false, null);
        Check(!exeInfo.Arguments.Contains(".dll", StringComparison.OrdinalIgnoreCase) &&
            exeInfo.Arguments.Contains("C:\\plain", StringComparison.Ordinal), "A single-file relaunch changed its arguments.");

        // Quoting rules: spaces, quotes, empty and trailing backslashes.
        Check(AdministratorLaunch.QuoteArgument(@"C:\plain\file.txt") == @"C:\plain\file.txt", "A plain argument was quoted.");
        Check(AdministratorLaunch.QuoteArgument("") == "\"\"", "An empty argument was not quoted.");
        Check(AdministratorLaunch.QuoteArgument(@"C:\My Folder\") == "\"C:\\My Folder\\\\\"",
            "A trailing backslash before the closing quote was not doubled.");
        Check(AdministratorLaunch.QuoteArgument("a\"b") == "\"a\\\"b\"", "An embedded quote was not escaped.");
        Check(AdministratorLaunch.QuoteArgument(@"\\server\share\한글.txt") == @"\\server\share\한글.txt",
            "A UNC argument without spaces was altered.");
        Check(AdministratorLaunch.JoinArguments(new[] { "one", "two words" }) == "one \"two words\"",
            "Argument joining is wrong.");
        return Task.CompletedTask;
    }

    internal static Task TestRetiredCommandsAndSettingsMenu(string sandbox)
    {
        foreach (string retired in new[] { "--nk-register-admin-task", "--nk-unregister-admin-tasks",
                     "--nk-create-admin-shortcut", "--nk-run-admin-task", "--nk-scheduled-admin" })
        {
            Check(NKExplorer.Program.IsUnsupportedInternalCommand([retired]), $"The retired command {retired} was not rejected.");
        }
        Check(!NKExplorer.Program.IsUnsupportedInternalCommand([AdministratorLaunch.ElevationMarker]) &&
            !NKExplorer.Program.IsUnsupportedInternalCommand(["--other-option"]) &&
            !NKExplorer.Program.IsUnsupportedInternalCommand(["C:\\folder"]), "A supported argument was mistaken for a retired command.");

        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string xaml = File.ReadAllText(Path.Combine(root, "UI", "MainWindow.axaml"));
        int view = xaml.IndexOf("보기(_V)", StringComparison.Ordinal);
        int help = xaml.IndexOf("도움말(_H)", StringComparison.Ordinal);
        int settings = xaml.IndexOf("설정…", StringComparison.Ordinal);
        int about = xaml.IndexOf("NKExplorer 정보", StringComparison.Ordinal);
        Check(view >= 0 && help > view && settings > help && about > settings,
            "Settings is not at the top of the Help menu.");
        Check(!xaml[view..help].Contains("설정…", StringComparison.Ordinal),
            "Settings is still inside the View menu.");
        Check(xaml.Contains("Icon=\"avares://NKExplorer/Assets/NKExplorer.png\"", StringComparison.Ordinal),
            "The main window does not use the generated application icon.");

        string installer = File.ReadAllText(Path.Combine(root, "installer", "NKExplorer.iss"));
        foreach (string retired in new[] { "admintask", "nk-register-admin-task", "nk-unregister-admin-tasks",
                     "nk-create-admin-shortcut", "nk-run-admin-task", "Task Scheduler", "작업 스케줄러" })
        {
            Check(!installer.Contains(retired, StringComparison.OrdinalIgnoreCase),
                $"The installer still contains the retired task-registration text: {retired}");
        }
        return Task.CompletedTask;
    }

    internal static async Task RunSettingsGeneralTest(string sandbox)
    {
        var dialog = new SettingsWindow(new UserSettings { AlwaysRunAsAdministrator = true, EnableDebugLogging = true }) { ShowInTaskbar = false };
        try
        {
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            Check(dialog.FindControl<CheckBox>("AlwaysAdminBox") is { IsChecked: true },
                "The general settings dialog did not load the saved administrator preference.");
            Check(dialog.FindControl<CheckBox>("DebugLogBox") is { IsChecked: true } &&
                dialog.BuildResult().EnableDebugLogging &&
                dialog.FindControl<TextBlock>("DebugLogPathText")!.Text!.Contains(NKExplorer.Diagnostics.DebugLog.DirectoryPath),
                "The debug logging preference or log location was not shown.");
            Check(dialog.FindControl<Button>("CreateShortcutButton") is null &&
                dialog.FindControl<Button>("RemoveShortcutButton") is null &&
                dialog.FindControl<TextBlock>("ShortcutStatusText") is null,
                "The retired administrator shortcut controls are still present in settings.");
            dialog.FindControl<Button>("DefaultsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Check(dialog.FindControl<CheckBox>("AlwaysAdminBox")!.IsChecked == false &&
                !dialog.BuildResult().AlwaysRunAsAdministrator,
                "Restoring defaults did not clear the administrator preference.");
            Check(dialog.FindControl<CheckBox>("DebugLogBox")!.IsChecked == false &&
                !dialog.BuildResult().EnableDebugLogging, "Restoring defaults did not disable debug logging.");
            Check(dialog.FindControl<CheckBox>("AlwaysAdminBox") is not null &&
                dialog.FindControl<CheckBox>("LongPathsBox") is { IsChecked: true },
                "Unrelated general settings changed while restoring defaults.");
            dialog.FindControl<CheckBox>("AlwaysAdminBox")!.IsChecked = true;
            dialog.FindControl<CheckBox>("DebugLogBox")!.IsChecked = true;
            await Task.Yield();
            Check(dialog.BuildResult().AlwaysRunAsAdministrator && dialog.BuildResult().EnableDebugLogging,
                "The general checkboxes did not round-trip.");
        }
        finally
        {
            try { dialog.Close(); } catch (Exception) { }
        }
    }
}
