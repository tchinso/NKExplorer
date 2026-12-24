using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NKExplorer.Configuration;
using NKExplorer.Shell;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;
using Button = Avalonia.Controls.Button;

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

    internal static Task TestAdministratorShortcut(string sandbox)
    {
        string root = Path.Combine(sandbox, "admin-shortcut");
        string desktop = Path.Combine(root, "desktop");
        string deploy = Path.Combine(root, "deploy");
        Directory.CreateDirectory(desktop);
        Directory.CreateDirectory(deploy);
        string target = Path.Combine(deploy, "NKExplorer.exe");
        File.WriteAllText(target, "fake deployed executable");

        var service = new DesktopAdministratorShortcut(desktop, target);
        string link = Path.Combine(desktop, DesktopAdministratorShortcut.ShortcutFileName);
        Check(service.ShortcutPath == link, "The shortcut name is not 'NKExplorer (관리자).lnk'.");
        Check(service.GetStatus().State == AdministratorShortcutState.Missing, "A fresh desktop did not report no shortcut.");
        Check(service.Remove().Outcome == AdministratorShortcutOutcome.NotFound, "Removing a missing shortcut did not say NotFound.");
        AdministratorShortcutResult created = service.Create();
        Check(created.Outcome == AdministratorShortcutOutcome.Created && File.Exists(link),
            $"Creating the administrator shortcut failed: {created.Message}");
        Check(service.GetStatus().State == AdministratorShortcutState.Current,
            "The created shortcut was not recognized as NKExplorer's own.");
        Check(service.Create().Outcome == AdministratorShortcutOutcome.AlreadyExists,
            "Creating an existing NKExplorer shortcut was not reported as already existing.");
        // The link must carry the "run as administrator" flag so Windows prompts on launch.
        bool hasRunAsFlag = RunOnSta(() =>
        {
            Type type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"))!;
            object instance = Activator.CreateInstance(type)!;
            try
            {
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)instance).Load(link, 0);
                var data = (IShellLinkDataListForTests)instance;
                data.GetFlags(out uint flags);
                return (flags & 0x00002000) != 0;
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(instance); }
        });
        Check(hasRunAsFlag, "The shortcut does not request administrator elevation when launched.");
        Check(service.Remove().Outcome == AdministratorShortcutOutcome.Removed && !File.Exists(link),
            "The NKExplorer shortcut could not be removed.");

        // A different owner's shortcut with the same name must never be overwritten or removed.
        string foreignTarget = Path.Combine(root, "OtherApp.exe");
        File.WriteAllText(foreignTarget, "other app");
        RunOnSta(() =>
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell")!;
            object shell = Activator.CreateInstance(shellType)!;
            object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { link })!;
            shortcut.GetType().InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { foreignTarget });
            shortcut.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
            return true;
        });
        Check(service.GetStatus().State == AdministratorShortcutState.DifferentTarget,
            "A foreign shortcut with the same name was not detected.");
        Check(service.Create().Outcome == AdministratorShortcutOutcome.Conflict && File.Exists(link),
            "Creating a shortcut overwrote or removed a foreign shortcut.");
        Check(service.Remove().Outcome == AdministratorShortcutOutcome.Conflict && File.Exists(link),
            "Removing deleted a foreign shortcut.");
        Check(service.Remove().Outcome == AdministratorShortcutOutcome.Conflict,
            "A foreign shortcut was deleted on a second attempt.");
        // A corrupt file with the shortcut name is also left alone.
        File.Delete(link);
        File.WriteAllText(link, "not a shortcut");
        Check(service.GetStatus().State == AdministratorShortcutState.DifferentTarget, "A corrupt shortcut was misidentified.");
        Check(service.Create().Outcome == AdministratorShortcutOutcome.Conflict && File.Exists(link),
            "Creating over a corrupt same-named file was not refused.");
        File.Delete(link);

        // A dotnet host or missing executable cannot be the shortcut target.
        string dotnet = Path.Combine(root, "dotnet.exe");
        File.WriteAllText(dotnet, "host");
        var devService = new DesktopAdministratorShortcut(desktop, dotnet);
        Check(devService.Create().Outcome == AdministratorShortcutOutcome.Failed && !File.Exists(link) &&
            !Directory.EnumerateFiles(desktop).Any(), "A dotnet-host shortcut was created.");
        var missingService = new DesktopAdministratorShortcut(desktop, Path.Combine(root, "gone", "NKExplorer.exe"));
        Check(missingService.Create().Outcome == AdministratorShortcutOutcome.Failed,
            "A missing executable produced a shortcut.");
        return Task.CompletedTask;
    }

    internal static async Task RunShortcutDialogTest(string sandbox)
    {
        var fake = new FakeShortcutService();
        var dialog = new SettingsWindow(new UserSettings(), fake) { ShowInTaskbar = false };
        try
        {
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            Check(fake.StatusCalls >= 1, "The shortcut status was not queried when the settings dialog opened.");
            var create = dialog.FindControl<Button>("CreateShortcutButton");
            var remove = dialog.FindControl<Button>("RemoveShortcutButton");
            var status = dialog.FindControl<TextBlock>("ShortcutStatusText");
            Check(create is not null && remove is not null && status is not null,
                "The administrator shortcut controls were not found.");
            create!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 100 && fake.CreateCalls == 0; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Dispatcher.UIThread.RunJobs();
            Check(fake.CreateCalls == 1 && status!.Text == fake.CreateResult.Message,
                "The create button did not invoke the injected shortcut service once or show its result.");
            remove!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 100 && fake.RemoveCalls == 0; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Dispatcher.UIThread.RunJobs();
            Check(fake.RemoveCalls == 1 && status!.Text == fake.RemoveResult.Message,
                "The remove button did not invoke the injected shortcut service once or show its result.");
        }
        finally
        {
            try { dialog.Close(); } catch (Exception) { }
        }
    }

    private static T RunOnSta<T>(Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.TrySetResult(action()); }
            catch (Exception error) { completion.TrySetException(error); }
        }) { IsBackground = true, Name = "NKExplorer shortcut reference" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.GetAwaiter().GetResult();
    }

    private sealed class FakeShortcutService : IAdministratorShortcutService
    {
        internal int StatusCalls, CreateCalls, RemoveCalls;
        internal AdministratorShortcutStatus StatusResult { get; } = new(AdministratorShortcutState.Missing, "테스트: 바로가기 없음");
        internal AdministratorShortcutResult CreateResult { get; } = new(AdministratorShortcutOutcome.Created, "테스트: 바로가기 생성됨");
        internal AdministratorShortcutResult RemoveResult { get; } = new(AdministratorShortcutOutcome.Removed, "테스트: 바로가기 제거됨");
        public AdministratorShortcutStatus GetStatus() { StatusCalls++; return StatusResult; }
        public AdministratorShortcutResult Create() { CreateCalls++; return CreateResult; }
        public AdministratorShortcutResult Remove() { RemoveCalls++; return RemoveResult; }
    }

    [ComImport, Guid("45e2b4ae-b1c3-11d0-b92f-00a0c90312e1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkDataListForTests
    {
        void AddDataBlock(IntPtr pDataBlock);
        void CopyDataBlockTo(uint dwSig, IntPtr pDataBlock);
        void RemoveDataBlock(uint dwSig);
        void GetFlags(out uint pdwFlags);
        void SetFlags(uint dwFlags);
    }
}
