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

    private const string TestSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    internal static Task TestAdministratorShortcut(string sandbox)
    {
        string root = Path.Combine(sandbox, "admin-shortcut");
        string desktop = Path.Combine(root, "desktop");
        string deploy = Path.Combine(root, "deploy");
        Directory.CreateDirectory(desktop);
        Directory.CreateDirectory(deploy);
        string target = Path.Combine(deploy, "NKExplorer.exe");
        File.WriteAllText(target, "fake installed executable");
        string link = Path.Combine(desktop, DesktopAdministratorShortcut.ShortcutFileName);
        InstallationInfo installed = InstallationInfo.Detect(target, deploy, deploy, TestSid, TestSid);
        InstallationInfo standalone = InstallationInfo.Detect(target, null, deploy, TestSid, TestSid);
        Check(installed.IsInstalled, "The test installation facts were not accepted.");
        var tasks = new FakeTaskService();
        var service = new DesktopAdministratorShortcut(installed, tasks, desktop);
        Check(service.ShortcutPath == link, "The shortcut name is not 'NKExplorer (관리자).lnk'.");
        AdministratorShortcutStatus fresh = service.GetStatus();
        Check(fresh.State == AdministratorShortcutState.Missing && fresh.Message.Contains("관리자 바로가기가 없습니다", StringComparison.Ordinal),
            "A fresh desktop with a registered task did not report the missing shortcut.");
        Check(!fresh.Message.Contains("승인이 필요", StringComparison.Ordinal), "The old approval-required message is still shown.");
        Check(service.Remove().Outcome == AdministratorShortcutOutcome.NotFound, "Removing a missing shortcut did not say NotFound.");
        AdministratorShortcutResult created = service.Create();
        Check(created.Outcome == AdministratorShortcutOutcome.Created && File.Exists(link),
            $"Creating the administrator shortcut failed: {created.Message}");
        ShortcutForTests createdInfo = ReadShortcutForTests(link);
        Check(SamePath(createdInfo.TargetPath, target) &&
            createdInfo.Arguments == "--nk-run-admin-task" &&
            SamePath(createdInfo.WorkingDirectory, deploy) &&
            createdInfo.Description == "NKExplorer (관리자)" &&
            SamePath(createdInfo.IconPath, target) && createdInfo.IconIndex == 0 && !createdInfo.RunAsAdmin,
            "The new shortcut does not target the installed exe with the fixed task launcher argument and no runas flag.");
        Check(service.GetStatus().State == AdministratorShortcutState.Current,
            "The created shortcut was not recognized as ready.");
        Check(!service.GetStatus().Message.Contains("승인이 필요", StringComparison.Ordinal),
            "The ready status still mentions an approval-required prompt.");
        Check(service.Create().Outcome == AdministratorShortcutOutcome.AlreadyExists,
            "Creating an existing NKExplorer shortcut was not reported as already existing.");
        Check(service.Remove().Outcome == AdministratorShortcutOutcome.Removed && !File.Exists(link),
            "The NKExplorer shortcut could not be removed.");

        // Task states are mapped to distinct guidance and block creation.
        tasks.StatusResult = new AdministratorTaskStatus(AdministratorTaskState.Missing, TaskDefinitionRules.MissingMessage);
        AdministratorShortcutStatus noTask = service.GetStatus();
        Check(noTask.State == AdministratorShortcutState.TaskMissing &&
            noTask.Message == "등록된 관리자 작업을 찾을 수 없습니다. Setup에서 관리자 실행 작업을 등록해 주세요.",
            "A missing task did not show the Setup guidance message.");
        Check(service.Create().Outcome == AdministratorShortcutOutcome.Failed && service.Create().Message == noTask.Message &&
            !File.Exists(link), "Shortcut creation succeeded without a registered task.");
        tasks.StatusResult = new AdministratorTaskStatus(AdministratorTaskState.Disabled, TaskDefinitionRules.DisabledMessage);
        Check(service.GetStatus().State == AdministratorShortcutState.TaskDisabled &&
            service.Create().Outcome == AdministratorShortcutOutcome.Failed, "A disabled task was not handled.");
        tasks.StatusResult = new AdministratorTaskStatus(AdministratorTaskState.Conflict, TaskDefinitionRules.ConflictMessage);
        Check(service.GetStatus().State == AdministratorShortcutState.TaskConflict &&
            service.Create().Outcome == AdministratorShortcutOutcome.Failed, "A task conflict was not handled.");
        tasks.StatusResult = new AdministratorTaskStatus(AdministratorTaskState.Unavailable, "작업 스케줄러 서비스가 중지되었거나 사용할 수 없습니다.");
        AdministratorShortcutStatus unavailable = service.GetStatus();
        Check(unavailable.State == AdministratorShortcutState.TaskUnavailable && unavailable.Message.Contains("서비스", StringComparison.Ordinal),
            "A stopped Task Scheduler service was not distinguished.");
        tasks.StatusResult = new AdministratorTaskStatus(AdministratorTaskState.Error, "error");
        Check(service.GetStatus().State == AdministratorShortcutState.TaskError, "A task error was not recorded.");
        tasks.StatusResult = new AdministratorTaskStatus(AdministratorTaskState.Current, TaskDefinitionRules.CurrentMessage);

        // Standalone and development launches cannot create or query task shortcuts.
        var standaloneTasks = new FakeTaskService();
        var standaloneService = new DesktopAdministratorShortcut(standalone, standaloneTasks, desktop);
        AdministratorShortcutStatus standaloneStatus = standaloneService.GetStatus();
        Check(standaloneStatus.State == AdministratorShortcutState.NotAvailable &&
            standaloneStatus.Message == "Standalone 버전에서는 관리자 작업 바로가기를 만들 수 없습니다.",
            "A standalone launch did not explain that the admin task is unavailable.");
        Check(standaloneService.Create().Outcome == AdministratorShortcutOutcome.Failed &&
            standaloneService.Create().Message == InstallationInfo.StandaloneMessage &&
            standaloneTasks.Calls == 0 && !File.Exists(link), "A standalone launch created a shortcut.");
        string devDir = Path.Combine(root, "dev");
        Directory.CreateDirectory(devDir);
        string devProcess = Path.Combine(devDir, "dotnet.exe");
        File.WriteAllText(devProcess, "host");
        InstallationInfo dev = InstallationInfo.Detect(devProcess, deploy, deploy, TestSid, TestSid);
        Check(!dev.IsInstalled && new DesktopAdministratorShortcut(dev, new FakeTaskService(), desktop).Create().Outcome ==
            AdministratorShortcutOutcome.Failed, "A development launch created a shortcut.");

        // A previous direct-run link with the old description, empty args and runas flag is migrated.
        CreateLegacyShortcut(link, target, deploy);
        ShortcutForTests legacy = ReadShortcutForTests(link);
        Check(legacy.RunAsAdmin && legacy.Arguments == "" && SamePath(legacy.TargetPath, target),
            "The legacy shortcut fixture is wrong.");
        Check(service.GetStatus().State == AdministratorShortcutState.Outdated, "A legacy link was not reported as outdated.");
        Check(service.Create().Outcome == AdministratorShortcutOutcome.Created, "A legacy shortcut could not be replaced.");
        ShortcutForTests migrated = ReadShortcutForTests(link);
        Check(SamePath(migrated.TargetPath, target) && migrated.Arguments == "--nk-run-admin-task" &&
            !migrated.RunAsAdmin, "A legacy shortcut was not replaced with the task-launching shortcut.");
        Check(service.Remove().Outcome == AdministratorShortcutOutcome.Removed, "The migrated shortcut could not be removed.");

        // A foreign target with the same name must never be overwritten or removed.
        string foreign = Path.Combine(root, "OtherApp.exe");
        File.WriteAllText(foreign, "other app");
        CreateForeignShortcut(link, foreign, "");
        Check(service.GetStatus().State == AdministratorShortcutState.DifferentTarget, "A foreign shortcut was not detected.");
        Check(service.Create().Outcome == AdministratorShortcutOutcome.Conflict && File.Exists(link),
            "Creating a shortcut overwrote a foreign shortcut.");
        Check(service.Remove().Outcome == AdministratorShortcutOutcome.Conflict && File.Exists(link),
            "Removing deleted a foreign shortcut.");
        File.Delete(link);

        // The right target with other arguments is also foreign.
        CreateForeignShortcut(link, target, "--other");
        Check(service.GetStatus().State == AdministratorShortcutState.DifferentTarget &&
            service.Create().Outcome == AdministratorShortcutOutcome.Conflict &&
            service.Remove().Outcome == AdministratorShortcutOutcome.Conflict && File.Exists(link),
            "A shortcut with other arguments was overwritten or removed.");
        File.Delete(link);

        // A corrupt same-named file is preserved.
        File.WriteAllText(link, "not a shortcut");
        Check(service.GetStatus().State == AdministratorShortcutState.DifferentTarget &&
            service.Create().Outcome == AdministratorShortcutOutcome.Conflict &&
            service.Remove().Outcome == AdministratorShortcutOutcome.Conflict && File.Exists(link),
            "A corrupt same-named file was touched.");
        File.Delete(link);

        // Remove still deletes a verified own link when the task is missing.
        Check(service.Create().Outcome == AdministratorShortcutOutcome.Created, "Creating the shortcut before removal failed.");
        tasks.StatusResult = new AdministratorTaskStatus(AdministratorTaskState.Missing, TaskDefinitionRules.MissingMessage);
        Check(service.GetStatus().State == AdministratorShortcutState.TaskMissing, "A missing task was not reported.");
        Check(service.Remove().Outcome == AdministratorShortcutOutcome.Removed && !File.Exists(link),
            "A verified shortcut could not be removed while its task was missing.");
        Check(tasks.RegisterCalls == 0 && tasks.RunCalls == 0 && tasks.UnregisterCalls == 0,
            "Shortcut management registered or ran tasks instead of using the registered task.");
        return Task.CompletedTask;
    }

    internal static async Task RunShortcutDialogTest(string sandbox)
    {
        var fake = new FakeShortcutService
        {
            StatusResult = new AdministratorShortcutStatus(AdministratorShortcutState.Missing,
                "관리자 바로가기가 없습니다. '관리자 바로가기 만들기'를 눌러 생성하세요.")
        };
        var dialog = new SettingsWindow(new UserSettings(), fake) { ShowInTaskbar = false };
        try
        {
            dialog.Show();
            var create = dialog.FindControl<Button>("CreateShortcutButton");
            var remove = dialog.FindControl<Button>("RemoveShortcutButton");
            var status = dialog.FindControl<TextBlock>("ShortcutStatusText");
            Check(create is not null && remove is not null && status is not null,
                "The administrator shortcut controls were not found.");
            Button createButton = create!;
            Button removeButton = remove!;
            TextBlock statusText = status!;
            await WaitForAsync(() => fake.StatusCalls >= 1 && statusText.Text == fake.StatusResult.Message);
            Check(fake.StatusCalls >= 1 && statusText.Text == fake.StatusResult.Message,
                "The dialog did not query the shortcut status off the UI thread and show it.");
            Check(createButton.IsEnabled && !removeButton.IsEnabled, "A missing shortcut should enable only the create button.");

            fake.CreateResult = new AdministratorShortcutResult(AdministratorShortcutOutcome.Created, "관리자 바로가기를 만들었습니다.");
            fake.StatusResult = new AdministratorShortcutStatus(AdministratorShortcutState.Current,
                "관리자 바로가기가 준비되어 있습니다. 실행하면 Windows 승인 없이 관리자 권한으로 NKExplorer가 실행됩니다.");
            createButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => fake.CreateCalls == 1 && statusText.Text == fake.CreateResult.Message &&
                removeButton.IsEnabled && !createButton.IsEnabled);
            Check(fake.CreateCalls == 1 && statusText.Text == fake.CreateResult.Message &&
                removeButton.IsEnabled && !createButton.IsEnabled,
                "The create button did not show its result and refresh the ready state.");

            fake.RemoveResult = new AdministratorShortcutResult(AdministratorShortcutOutcome.Removed, "관리자 바로가기를 제거했습니다.");
            fake.StatusResult = new AdministratorShortcutStatus(AdministratorShortcutState.Missing,
                "관리자 바로가기가 없습니다. '관리자 바로가기 만들기'를 눌러 생성하세요.");
            removeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => fake.RemoveCalls == 1 && statusText.Text == fake.RemoveResult.Message &&
                createButton.IsEnabled && !removeButton.IsEnabled);
            Check(fake.RemoveCalls == 1 && statusText.Text == fake.RemoveResult.Message &&
                createButton.IsEnabled && !removeButton.IsEnabled,
                "The remove button did not show its result and refresh the missing state.");
        }
        finally
        {
            try { dialog.Close(); } catch (Exception) { }
        }

        var missingTaskFake = new FakeShortcutService
        {
            StatusResult = new AdministratorShortcutStatus(AdministratorShortcutState.TaskMissing, TaskDefinitionRules.MissingMessage)
        };
        var taskDialog = new SettingsWindow(new UserSettings(), missingTaskFake) { ShowInTaskbar = false };
        try
        {
            taskDialog.Show();
            var create = taskDialog.FindControl<Button>("CreateShortcutButton");
            var remove = taskDialog.FindControl<Button>("RemoveShortcutButton");
            var status = taskDialog.FindControl<TextBlock>("ShortcutStatusText");
            await WaitForAsync(() => missingTaskFake.StatusCalls >= 1 && status!.Text == TaskDefinitionRules.MissingMessage);
            Check(status!.Text == "등록된 관리자 작업을 찾을 수 없습니다. Setup에서 관리자 실행 작업을 등록해 주세요.",
                "The settings dialog did not show the task-missing guidance.");
            Check(!create!.IsEnabled && !remove!.IsEnabled,
                "The task-missing state kept shortcut buttons enabled.");
        }
        finally
        {
            try { taskDialog.Close(); } catch (Exception) { }
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 300 && !condition(); attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static bool SamePath(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) &&
        string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);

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

    private static void CreateForeignShortcut(string link, string target, string arguments)
    {
        RunOnSta(() =>
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell")!;
            object shell = Activator.CreateInstance(shellType)!;
            object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { link })!;
            shortcut.GetType().InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { target });
            if (arguments.Length > 0)
                shortcut.GetType().InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { arguments });
            shortcut.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            Marshal.FinalReleaseComObject(shortcut);
            Marshal.FinalReleaseComObject(shell);
            return true;
        });
    }

    private static void CreateLegacyShortcut(string link, string target, string workingDirectory)
    {
        RunOnSta(() =>
        {
            Type type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"))!;
            object instance = Activator.CreateInstance(type)!;
            try
            {
                var linkObject = (IShellLinkWForTests)instance;
                linkObject.SetPath(target);
                linkObject.SetArguments("");
                linkObject.SetWorkingDirectory(workingDirectory);
                linkObject.SetDescription("NKExplorer (관리자)");
                linkObject.SetIconLocation(target, 0);
                var data = (IShellLinkDataListForTests)instance;
                data.GetFlags(out uint flags);
                data.SetFlags(flags | 0x2000);
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)instance).Save(link, true);
            }
            finally { Marshal.FinalReleaseComObject(instance); }
            return true;
        });
    }

    private static ShortcutForTests ReadShortcutForTests(string link) => RunOnSta(() =>
    {
        Type type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"))!;
        object instance = Activator.CreateInstance(type)!;
        try
        {
            ((System.Runtime.InteropServices.ComTypes.IPersistFile)instance).Load(link, 0);
            var linkObject = (IShellLinkWForTests)instance;
            var target = new StringBuilder(1024);
            linkObject.GetPath(target, target.Capacity, IntPtr.Zero, 0);
            var arguments = new StringBuilder(1024);
            linkObject.GetArguments(arguments, arguments.Capacity);
            var workingDirectory = new StringBuilder(1024);
            linkObject.GetWorkingDirectory(workingDirectory, workingDirectory.Capacity);
            var description = new StringBuilder(1024);
            linkObject.GetDescription(description, description.Capacity);
            var icon = new StringBuilder(1024);
            linkObject.GetIconLocation(icon, icon.Capacity, out int iconIndex);
            ((IShellLinkDataListForTests)instance).GetFlags(out uint flags);
            return new ShortcutForTests(target.ToString(), arguments.ToString(), workingDirectory.ToString(),
                description.ToString(), icon.ToString(), iconIndex, (flags & 0x2000) != 0);
        }
        finally { Marshal.FinalReleaseComObject(instance); }
    });

    private sealed record ShortcutForTests(string TargetPath, string Arguments, string WorkingDirectory,
        string Description, string IconPath, int IconIndex, bool RunAsAdmin);

    internal sealed class FakeShortcutService : IAdministratorShortcutService
    {
        internal int StatusCalls, CreateCalls, RemoveCalls;
        internal int Calls => StatusCalls + CreateCalls + RemoveCalls;
        internal AdministratorShortcutStatus StatusResult { get; set; } = new(AdministratorShortcutState.Missing, "테스트: 바로가기 없음");
        internal AdministratorShortcutResult CreateResult { get; set; } = new(AdministratorShortcutOutcome.Created, "테스트: 바로가기 생성됨");
        internal AdministratorShortcutResult RemoveResult { get; set; } = new(AdministratorShortcutOutcome.Removed, "테스트: 바로가기 제거됨");
        public AdministratorShortcutStatus GetStatus() { StatusCalls++; return StatusResult; }
        public AdministratorShortcutResult Create() { CreateCalls++; return CreateResult; }
        public AdministratorShortcutResult Remove() { RemoveCalls++; return RemoveResult; }
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkWForTests
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        int Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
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
