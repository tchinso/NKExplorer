using System.ComponentModel;
using System.Runtime.InteropServices;
using NKExplorer.Shell;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

/// <summary>Pure task definition, installation, command and shortcut decision tests (no real Task Scheduler).</summary>
internal static class AdministratorTaskTests
{
    private const string UserSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1002";

    internal static Task TestTaskDefinitionRules(string sandbox)
    {
        string root = Path.Combine(sandbox, "admin-task-rules");
        string fixedDir = Path.Combine(root, "Protected Install", "NKExplorer");
        Directory.CreateDirectory(fixedDir);
        string exe = Path.Combine(fixedDir, "NKExplorer.exe");
        File.WriteAllText(exe, "installed executable");

        InstallationInfo installed = InstallationInfo.Detect(exe, fixedDir, fixedDir, UserSid, UserSid);
        Check(installed.IsInstalled && installed.ExecutablePath == exe && installed.Problem is null,
            "An installed protected copy was not recognized.");
        Check(installed.MatchesInteractiveSession, "The interactive session SID should match the installing user.");
        InstallationInfo trailing = InstallationInfo.Detect(exe, fixedDir + "\\", fixedDir + "\\", UserSid, UserSid);
        Check(trailing.IsInstalled, "A trailing separator hid the registered install path.");
        InstallationInfo otherUser = InstallationInfo.Detect(exe, fixedDir, fixedDir, UserSid, OtherSid);
        Check(otherUser.IsInstalled && !otherUser.MatchesInteractiveSession,
            "Another interactive user was not detected as a session mismatch.");
        InstallationInfo standalone = InstallationInfo.Detect(exe, null, fixedDir, UserSid, UserSid);
        Check(!standalone.IsInstalled && standalone.Problem == InstallationInfo.StandaloneMessage,
            "A standalone launch did not report the standalone message.");
        InstallationInfo wrongProcess = InstallationInfo.Detect(Path.Combine(root, "Other.exe"), fixedDir, fixedDir, UserSid, UserSid);
        Check(!wrongProcess.IsInstalled, "A different process path was accepted as the installed copy.");
        InstallationInfo otherDirectory = InstallationInfo.Detect(exe, Path.Combine(root, "UserWritable"), fixedDir, UserSid, UserSid);
        Check(!otherDirectory.IsInstalled && otherDirectory.Problem == InstallationInfo.StandaloneMessage,
            "A mismatched registered install path was accepted.");
        File.Delete(exe);
        Check(!InstallationInfo.Detect(exe, fixedDir, fixedDir, UserSid, UserSid).IsInstalled,
            "A missing installed executable was accepted.");
        File.WriteAllText(exe, "installed executable");
        Check(!InstallationInfo.Detect(exe, fixedDir, fixedDir, "not-a-sid", "not-a-sid").IsInstalled,
            "An invalid user SID was accepted.");

        AdministratorTaskSpec spec = AdministratorTaskSpec.ForInstallation(installed);
        Check(spec.IsStructurallyValid(out _) && spec.MatchesInstallation(installed, out _),
            "The fixed installed task specification is not valid.");
        Check(spec.TaskName == @"\NyanKatSoft.NKExplorer.Admin." + UserSid &&
            spec.ExecutablePath == exe && spec.Arguments == "--nk-scheduled-admin" &&
            spec.WorkingDirectory == fixedDir && spec.ProductId == "NyanKatSoft.NKExplorer.Admin",
            "The task name or fixed target values are wrong.");

        // Tampered definitions are rejected before any COM call.
        Check(!(spec with { Arguments = "--other" }).IsStructurallyValid(out _), "An arbitrary task argument was accepted.");
        Check(!(spec with { Arguments = "--nk-scheduled-admin extra" }).IsStructurallyValid(out _),
            "Extra scheduled arguments were accepted.");
        Check(!(spec with { ExecutablePath = Path.Combine(root, "Other.exe") }).IsStructurallyValid(out _),
            "An arbitrary executable was accepted.");
        Check(!(spec with { WorkingDirectory = root, ExecutablePath = exe }).IsStructurallyValid(out _),
            "A mismatched working directory was accepted.");
        Check(!(spec with { TaskName = @"\Other.Task" }).IsStructurallyValid(out _), "An arbitrary task name was accepted.");
        Check(!(spec with { UserSid = OtherSid }).MatchesInstallation(installed, out _),
            "A task specification for another user was accepted.");
        Check(!(spec with { TaskName = @"\NyanKatSoft.NKExplorer.Admin.S-1-5-21;x" , UserSid = "S-1-5-21;x" }).IsStructurallyValid(out _),
            "A SID containing SDDL syntax was accepted.");
        Check(!spec.MatchesInstallation(standalone, out _), "A standalone installation accepted an admin task.");
        string sddl = TaskDefinitionRules.BuildTaskSddl(UserSid);
        Check(sddl == "O:BAD:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;FR;;;" + UserSid + ")" && !sddl.Contains("WD", StringComparison.Ordinal),
            "The task security descriptor does not restrict access to SYSTEM, Administrators and the user.");

        TaskDefinitionSnapshot owned = Snapshot(spec);
        Check(TaskDefinitionRules.Classify(owned, spec).State == AdministratorTaskState.Current,
            "An exact owned task definition was not classified as current.");
        AdministratorTaskStatus missing = TaskDefinitionRules.Classify(null, spec);
        Check(missing.State == AdministratorTaskState.Missing && missing.Message == TaskDefinitionRules.MissingMessage &&
            missing.Message.Contains("등록된 관리자 작업을 찾을 수 없습니다. Setup에서", StringComparison.Ordinal),
            "A missing task did not show the Setup guidance.");
        Check(missing.Message == "등록된 관리자 작업을 찾을 수 없습니다. Setup에서 관리자 실행 작업을 등록해 주세요.",
            "The missing task message changed.");
        AdministratorTaskStatus disabled = TaskDefinitionRules.Classify(owned with { Settings = owned.Settings with { Enabled = false } }, spec);
        Check(disabled.State == AdministratorTaskState.Disabled && disabled.Message.Contains("비활성화", StringComparison.Ordinal),
            "A disabled task was not classified as disabled.");
        Check(disabled.State != AdministratorTaskState.Current, "A disabled task was treated as current.");

        // Every action, trigger, principal and settings mismatch is a conflict, never an updatable task.
        var mismatches = new (string Name, TaskDefinitionSnapshot Snapshot)[]
        {
            ("extra trigger", owned with { TriggerCount = 1 }),
            ("extra action", owned with { Actions = [.. owned.Actions, owned.Actions[0]] }),
            ("no action", owned with { Actions = [] }),
            ("non-exec action", owned with { Actions = [owned.Actions[0] with { Type = "ComHandler" }] }),
            ("different executable", owned with { Actions = [owned.Actions[0] with { Path = Path.Combine(root, "Other.exe") }] }),
            ("different arguments", owned with { Actions = [owned.Actions[0] with { Arguments = "--other" }] }),
            ("different working directory", owned with { Actions = [owned.Actions[0] with { WorkingDirectory = root }] }),
            ("different name", owned with { Name = @"\Other.Task" }),
            ("different user", owned with { Principal = owned.Principal with { UserId = OtherSid } }),
            ("group principal", owned with { Principal = owned.Principal with { GroupId = "BUILTIN\\Users" } }),
            ("password logon", owned with { Principal = owned.Principal with { LogonType = 1 } }),
            ("limited run level", owned with { Principal = owned.Principal with { RunLevel = 0 } }),
            ("hidden task", owned with { Settings = owned.Settings with { Hidden = true } }),
            ("execution time limit", owned with { Settings = owned.Settings with { ExecutionTimeLimit = "PT1H" } }),
            ("battery stop", owned with { Settings = owned.Settings with { StopIfGoingOnBatteries = true } }),
            ("battery disallow", owned with { Settings = owned.Settings with { DisallowStartIfOnBatteries = true } }),
            ("queued instances", owned with { Settings = owned.Settings with { MultipleInstances = 1 } }),
            ("demand start disabled", owned with { Settings = owned.Settings with { AllowDemandStart = false } })
        };
        foreach ((string name, TaskDefinitionSnapshot snapshot) in mismatches)
        {
            AdministratorTaskStatus status = TaskDefinitionRules.Classify(snapshot, spec);
            Check(status.State == AdministratorTaskState.Conflict, $"A task with {name} was not treated as a conflict.");
            Check(!TaskDefinitionRules.IsOwned(snapshot, spec, out _), $"A task with {name} was accepted as owned.");
        }
        Check(!TaskDefinitionRules.IsOwned(owned, spec with { Arguments = "--other" }, out _),
            "An invalid specification was accepted as owned.");

        Check(TaskDefinitionRules.ClassifyComFailure(new COMException("denied", unchecked((int)0x80070005))) is
            { State: AdministratorTaskState.Unavailable } accessDenied && accessDenied.Message.Contains("권한 거부", StringComparison.Ordinal),
            "An access-denied COM failure was not classified.");
        Check(TaskDefinitionRules.ClassifyComFailure(new COMException("stopped", unchecked((int)0x80070422))) is
            { State: AdministratorTaskState.Unavailable } serviceStopped && serviceStopped.Message.Contains("서비스", StringComparison.Ordinal),
            "A stopped Task Scheduler service was not classified.");
        Check(TaskDefinitionRules.ClassifyComFailure(new COMException("other", unchecked((int)0x80004005))) is
            { State: AdministratorTaskState.Error } otherError && otherError.Message.Contains("확인할 수 없습니다", StringComparison.Ordinal),
            "An unexpected COM failure was not classified as an error.");
        return Task.CompletedTask;
    }

    internal static Task TestAdministratorCommands(string sandbox)
    {
        string root = Path.Combine(sandbox, "admin-commands");
        string fixedDir = Path.Combine(root, "NKExplorer");
        Directory.CreateDirectory(fixedDir);
        string exe = Path.Combine(fixedDir, "NKExplorer.exe");
        File.WriteAllText(exe, "installed executable");
        InstallationInfo installed = InstallationInfo.Detect(exe, fixedDir, fixedDir, UserSid, UserSid);
        InstallationInfo otherSession = InstallationInfo.Detect(exe, fixedDir, fixedDir, UserSid, OtherSid);
        InstallationInfo standalone = InstallationInfo.Detect(exe, null, fixedDir, UserSid, UserSid);

        // Normal launches and partial matches are not internal commands.
        Check(!AdministratorCommand.TryHandle([], out _), "An empty command line was handled as an internal command.");
        Check(!AdministratorCommand.TryHandle(["C:\\folder"], out _), "A normal folder argument was handled as a command.");
        Check(!AdministratorCommand.TryHandle(["--nk-scheduled-admin"], out _) && AdministratorCommand.IsScheduledAdmin(["--nk-scheduled-admin"]),
            "The scheduled task body was mistaken for a maintenance command.");
        foreach (string command in new[] { "--nk-register-admin-task", "--nk-unregister-admin-tasks", "--nk-create-admin-shortcut", "--nk-run-admin-task" })
        {
            var fakeTasks = new FakeTaskService();
            var fakeShortcut = new AdministratorLaunchTests.FakeShortcutService();
            int errors = 0;
            Check(AdministratorCommand.TryHandle([command, "extra"], out int exit, installed, fakeTasks, fakeShortcut,
                _ => errors++, () => true) && exit == AdministratorCommand.UsageError &&
                fakeTasks.Calls == 0 && fakeShortcut.Calls == 0 && errors == 0,
                $"An internal command with extra arguments was not rejected: {command}");
        }

        // Scheduled body: exact argument, installed copy and a real admin token are all required.
        Check(AdministratorCommand.CanRunScheduledAdmin(["--nk-scheduled-admin"], out int okExit, installed, () => true) && okExit == 0,
            "A valid scheduled task body was refused.");
        Check(!AdministratorCommand.CanRunScheduledAdmin(["--nk-scheduled-admin", "extra"], out int extraExit, installed, () => true) &&
            extraExit == AdministratorCommand.UsageError, "A scheduled admin with extra args was accepted.");
        Check(!AdministratorCommand.CanRunScheduledAdmin(["--nk-scheduled-admin"], out int notInstalledExit, standalone, () => true) &&
            notInstalledExit == AdministratorCommand.NotInstalled, "A standalone scheduled admin was accepted.");
        Check(!AdministratorCommand.CanRunScheduledAdmin(["--nk-scheduled-admin"], out int notElevatedExit, installed, () => false) &&
            notElevatedExit == AdministratorCommand.NotElevated, "A non-admin scheduled admin was accepted.");

        // Register: not installed, not elevated, wrong interactive user and conflicts are distinct.
        var tasks = new FakeTaskService();
        var shortcuts = new AdministratorLaunchTests.FakeShortcutService();
        Check(AdministratorCommand.TryHandle(["--nk-register-admin-task"], out int e1, standalone, tasks, shortcuts, null, () => true) &&
            e1 == AdministratorCommand.NotInstalled && tasks.RegisterCalls == 0, "Standalone registration was attempted.");
        Check(AdministratorCommand.TryHandle(["--nk-register-admin-task"], out int e2, installed, tasks, shortcuts, null, () => false) &&
            e2 == AdministratorCommand.NotElevated && tasks.RegisterCalls == 0, "Registration without elevation was attempted.");
        Check(AdministratorCommand.TryHandle(["--nk-register-admin-task"], out int e3, otherSession, tasks, shortcuts, null, () => true) &&
            e3 == AdministratorCommand.WrongInteractiveUser && tasks.RegisterCalls == 0,
            "Registration with another administrator's credentials was attempted.");
        Check(AdministratorCommand.TryHandle(["--nk-register-admin-task"], out int e4, installed, tasks, shortcuts, null, () => true) &&
            e4 == AdministratorCommand.Success && tasks.RegisterCalls == 1 && tasks.LastSpec == AdministratorTaskSpec.ForInstallation(installed),
            "A valid registration did not reach the task service with the fixed spec.");
        tasks.RegisterResult = new AdministratorTaskResult(false, "conflict", AdministratorCommand.Conflict);
        Check(AdministratorCommand.TryHandle(["--nk-register-admin-task"], out int e5, installed, tasks, shortcuts, null, () => true) &&
            e5 == AdministratorCommand.Conflict, "A task conflict code was not propagated.");
        tasks.RegisterResult = new AdministratorTaskResult(false, "failed", 0);
        Check(AdministratorCommand.TryHandle(["--nk-register-admin-task"], out int e6, installed, tasks, shortcuts, null, () => true) &&
            e6 == AdministratorCommand.Failed, "A registration failure with no code was not normalized.");
        tasks.RegisterResult = new AdministratorTaskResult(true, "ok");
        tasks.Calls = 0;

        // Shortcut creation and unregistration map results without running anything.
        shortcuts.CreateResult = new AdministratorShortcutResult(AdministratorShortcutOutcome.Created, "created");
        Check(AdministratorCommand.TryHandle(["--nk-create-admin-shortcut"], out int c1, standalone, tasks, shortcuts) &&
            c1 == AdministratorCommand.NotInstalled && shortcuts.CreateCalls == 0, "Standalone shortcut creation was attempted.");
        Check(AdministratorCommand.TryHandle(["--nk-create-admin-shortcut"], out int c2, installed, tasks, shortcuts) &&
            c2 == 0 && shortcuts.CreateCalls == 1 && tasks.Calls == 0, "Shortcut creation did not reach the shortcut service alone.");
        shortcuts.CreateResult = new AdministratorShortcutResult(AdministratorShortcutOutcome.AlreadyExists, "exists");
        Check(AdministratorCommand.TryHandle(["--nk-create-admin-shortcut"], out int c3, installed, tasks, shortcuts) && c3 == 0,
            "An existing shortcut was reported as a failure.");
        shortcuts.CreateResult = new AdministratorShortcutResult(AdministratorShortcutOutcome.Conflict, "conflict");
        Check(AdministratorCommand.TryHandle(["--nk-create-admin-shortcut"], out int c4, installed, tasks, shortcuts) && c4 == AdministratorCommand.Conflict,
            "A shortcut conflict was not propagated.");
        shortcuts.CreateResult = new AdministratorShortcutResult(AdministratorShortcutOutcome.Failed, "failed");
        Check(AdministratorCommand.TryHandle(["--nk-create-admin-shortcut"], out int c5, installed, tasks, shortcuts) && c5 == AdministratorCommand.Failed,
            "A shortcut failure was not propagated.");
        shortcuts.CreateResult = new AdministratorShortcutResult(AdministratorShortcutOutcome.Created, "created");

        shortcuts.RemoveResult = new AdministratorShortcutResult(AdministratorShortcutOutcome.NotFound, "none");
        Check(AdministratorCommand.TryHandle(["--nk-unregister-admin-tasks"], out int u1, installed, tasks, shortcuts, null, () => false) &&
            u1 == AdministratorCommand.NotElevated && tasks.UnregisterCalls == 0, "Unregistration without elevation was attempted.");
        Check(AdministratorCommand.TryHandle(["--nk-unregister-admin-tasks"], out int u2, installed, tasks, shortcuts, null, () => true) &&
            u2 == 0 && tasks.UnregisterCalls == 1 && shortcuts.RemoveCalls == 1, "Unregistration did not clean task and shortcut.");
        shortcuts.RemoveResult = new AdministratorShortcutResult(AdministratorShortcutOutcome.Conflict, "other link");
        Check(AdministratorCommand.TryHandle(["--nk-unregister-admin-tasks"], out int u3, installed, tasks, shortcuts, null, () => true) &&
            u3 == AdministratorCommand.Conflict, "An unowned shortcut was deleted during unregistration.");
        shortcuts.RemoveResult = new AdministratorShortcutResult(AdministratorShortcutOutcome.Removed, "removed");
        tasks.UnregisterResult = new AdministratorTaskResult(false, "other task", AdministratorCommand.Conflict);
        Check(AdministratorCommand.TryHandle(["--nk-unregister-admin-tasks"], out int u4, installed, tasks, shortcuts, null, () => true) &&
            u4 == AdministratorCommand.Conflict, "A task conflict during unregistration was not propagated.");
        tasks.UnregisterResult = new AdministratorTaskResult(true, "ok");

        // Running the task never falls back to runas; failures show one notice.
        int messages = 0;
        string? shown = null;
        tasks.RunResult = new AdministratorTaskResult(true, "started");
        Check(AdministratorCommand.TryHandle(["--nk-run-admin-task"], out int r1, installed, tasks, shortcuts,
            message => { messages++; shown = message; }) && r1 == 0 && messages == 0, "A successful task launch failed.");
        tasks.RunResult = new AdministratorTaskResult(false, "등록된 관리자 작업을 찾을 수 없습니다. Setup에서 관리자 실행 작업을 등록해 주세요.", AdministratorCommand.NotInstalled);
        Check(AdministratorCommand.TryHandle(["--nk-run-admin-task"], out int r2, installed, tasks, shortcuts,
            message => { messages++; shown = message; }) && r2 == AdministratorCommand.NotInstalled &&
            messages == 1 && shown == tasks.RunResult.Message, "A task launch failure did not show exactly one message.");
        messages = 0;
        Check(AdministratorCommand.TryHandle(["--nk-run-admin-task"], out int r3, standalone, tasks, shortcuts,
            message => { messages++; shown = message; }) && r3 == AdministratorCommand.NotInstalled && messages == 1 &&
            shown == InstallationInfo.StandaloneMessage, "A standalone launch did not show the standalone notice once.");
        return Task.CompletedTask;
    }

    private static TaskDefinitionSnapshot Snapshot(AdministratorTaskSpec spec) => new(
        spec.TaskName,
        [new TaskActionDefinition("Exec", spec.ExecutablePath, spec.Arguments, spec.WorkingDirectory)],
        0,
        new TaskPrincipalDefinition(spec.UserSid, null, 3, 1),
        new TaskSettingsDefinition(true, false, "PT0S", false, false, 0, true));
}

/// <summary>Injected task service double; never touches the real Task Scheduler.</summary>
internal sealed class FakeTaskService : IAdministratorTaskService
{
    public int Calls, RegisterCalls, RunCalls, UnregisterCalls;
    public AdministratorTaskSpec? LastSpec;
    public AdministratorTaskStatus StatusResult { get; set; } = new(AdministratorTaskState.Current, TaskDefinitionRules.CurrentMessage);
    public AdministratorTaskResult RegisterResult { get; set; } = new(true, "ok");
    public AdministratorTaskResult RunResult { get; set; } = new(true, "started");
    public AdministratorTaskResult UnregisterResult { get; set; } = new(true, "ok");

    public AdministratorTaskStatus GetStatus(AdministratorTaskSpec spec)
    {
        Calls++;
        LastSpec = spec;
        return StatusResult;
    }

    public AdministratorTaskResult Register(AdministratorTaskSpec spec)
    {
        Calls++;
        RegisterCalls++;
        LastSpec = spec;
        return RegisterResult;
    }

    public AdministratorTaskResult Run(AdministratorTaskSpec spec)
    {
        Calls++;
        RunCalls++;
        LastSpec = spec;
        return RunResult;
    }

    public AdministratorTaskResult Unregister(AdministratorTaskSpec spec)
    {
        Calls++;
        UnregisterCalls++;
        LastSpec = spec;
        return UnregisterResult;
    }
}
