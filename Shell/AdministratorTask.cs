using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace NKExplorer.Shell;

internal sealed record TaskActionDefinition(string Type, string Path, string Arguments, string WorkingDirectory);

internal sealed record TaskPrincipalDefinition(string? UserId, string? GroupId, int LogonType, int RunLevel);

internal sealed record TaskSettingsDefinition(bool Enabled, bool Hidden, string ExecutionTimeLimit,
    bool DisallowStartIfOnBatteries, bool StopIfGoingOnBatteries, int MultipleInstances, bool AllowDemandStart);

internal sealed record TaskDefinitionSnapshot(string Name, IReadOnlyList<TaskActionDefinition> Actions, int TriggerCount,
    TaskPrincipalDefinition Principal, TaskSettingsDefinition Settings);

internal enum AdministratorTaskState { Missing, Current, Disabled, Conflict, Unavailable, Error }

internal sealed record AdministratorTaskStatus(AdministratorTaskState State, string Message);

internal sealed record AdministratorTaskResult(bool Success, string Message, int ExitCode = 0);

internal interface IAdministratorTaskService
{
    AdministratorTaskStatus GetStatus(AdministratorTaskSpec spec);
    AdministratorTaskResult Register(AdministratorTaskSpec spec);
    AdministratorTaskResult Run(AdministratorTaskSpec spec);
    AdministratorTaskResult Unregister(AdministratorTaskSpec spec);
}

/// <summary>
/// The fixed definition of one user's elevated NKExplorer task. Only the
/// verified installed executable under the protected install directory and one
/// fixed argument are ever accepted; no caller-supplied target or arguments.
/// </summary>
internal sealed record AdministratorTaskSpec(string TaskName, string ProductId, string ExecutablePath,
    string WorkingDirectory, string Arguments, string UserSid)
{
    internal const string Product = "NyanKatSoft.NKExplorer.Admin";
    internal const string ScheduledAdminArgument = "--nk-scheduled-admin";
    internal const string RunTaskArgument = "--nk-run-admin-task";
    internal const int RunLevelHighest = 1;
    internal const int LogonInteractiveToken = 3;
    internal const int MultipleInstancesParallel = 0;

    internal static string TaskNameFor(string sid) => @"\NyanKatSoft.NKExplorer.Admin." + sid;

    internal static AdministratorTaskSpec ForInstallation(InstallationInfo installation) =>
        new(TaskNameFor(installation.UserSid), Product, installation.ExecutablePath, installation.FixedDirectory,
            ScheduledAdminArgument, installation.UserSid);

    internal bool MatchesInstallation(InstallationInfo installation, out string reason)
    {
        if (!installation.IsInstalled)
        {
            reason = installation.Problem ?? "설치된 NKExplorer에서만 관리자 작업을 사용할 수 있습니다.";
            return false;
        }
        if (!IsStructurallyValid(out reason)) return false;
        if (!string.Equals(UserSid, installation.UserSid, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(ExecutablePath, installation.ExecutablePath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(WorkingDirectory, installation.FixedDirectory, StringComparison.OrdinalIgnoreCase))
        {
            reason = "관리자 작업 대상이 현재 설치된 NKExplorer와 일치하지 않습니다.";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    internal bool IsStructurallyValid(out string reason)
    {
        if (!IsSid(UserSid))
        {
            reason = "사용자 SID를 확인할 수 없습니다.";
            return false;
        }
        if (!string.Equals(TaskName, TaskNameFor(UserSid), StringComparison.OrdinalIgnoreCase))
        {
            reason = "관리자 작업 이름이 현재 사용자와 일치하지 않습니다.";
            return false;
        }
        if (!string.Equals(ProductId, Product, StringComparison.Ordinal) ||
            !string.Equals(Arguments, ScheduledAdminArgument, StringComparison.Ordinal))
        {
            reason = "관리자 작업 정의가 고정된 NKExplorer 작업과 일치하지 않습니다.";
            return false;
        }
        try
        {
            if (!Path.IsPathFullyQualified(ExecutablePath) || !Path.IsPathFullyQualified(WorkingDirectory) ||
                !string.Equals(ExecutablePath, Path.Combine(WorkingDirectory, "NKExplorer.exe"), StringComparison.OrdinalIgnoreCase))
            {
                reason = "관리자 작업 실행 파일이 설치 폴더의 NKExplorer.exe가 아닙니다.";
                return false;
            }
        }
        catch (ArgumentException)
        {
            reason = "관리자 작업 경로가 올바르지 않습니다.";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    internal static bool IsSid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith("S-", StringComparison.OrdinalIgnoreCase)) return false;
        string[] parts = value.Split('-');
        if (parts.Length < 3) return false;
        for (int index = 1; index < parts.Length; index++)
        {
            if (parts[index].Length == 0) return false;
            if (!parts[index].All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F')) return false;
        }
        return parts[0] == "S";
    }
}

/// <summary>Pure task-definition ownership and status rules, independent of COM.</summary>
internal static class TaskDefinitionRules
{
    internal const string MissingMessage = "등록된 관리자 작업을 찾을 수 없습니다. Setup에서 관리자 실행 작업을 등록해 주세요.";
    internal const string CurrentMessage = "등록된 관리자 작업이 준비되어 있습니다.";
    internal const string DisabledMessage = "등록된 관리자 작업이 비활성화되어 있습니다. Setup에서 다시 등록해 주세요.";
    internal const string ConflictMessage = "같은 이름의 다른 작업이 등록되어 있어 수정하지 않았습니다.";

    internal static bool IsOwned(TaskDefinitionSnapshot snapshot, AdministratorTaskSpec spec, out string reason)
    {
        if (!spec.IsStructurallyValid(out reason)) return false;
        string name = snapshot.Name.StartsWith('\\') ? snapshot.Name : "\\" + snapshot.Name;
        if (!string.Equals(name, spec.TaskName, StringComparison.OrdinalIgnoreCase))
        {
            reason = "작업 이름이 다릅니다.";
            return false;
        }
        if (snapshot.Actions.Count != 1)
        {
            reason = "작업 동작이 하나가 아닙니다.";
            return false;
        }
        TaskActionDefinition action = snapshot.Actions[0];
        bool samePath = PathEquals(action.Path, spec.ExecutablePath);
        bool sameDirectory = PathEquals(action.WorkingDirectory, spec.WorkingDirectory);
        if (!string.Equals(action.Type, "Exec", StringComparison.OrdinalIgnoreCase) ||
            !samePath || !sameDirectory ||
            !string.Equals(action.Arguments, spec.Arguments, StringComparison.Ordinal))
        {
            reason = "작업 실행 대상이나 인자가 NKExplorer 관리자 작업과 다릅니다.";
            return false;
        }
        if (snapshot.TriggerCount != 0)
        {
            reason = "관리자 작업에 트리거나 자동 시작이 설정되어 있습니다.";
            return false;
        }
        TaskPrincipalDefinition principal = snapshot.Principal;
        if (!string.Equals(principal.UserId, spec.UserSid, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(principal.GroupId) ||
            principal.LogonType != AdministratorTaskSpec.LogonInteractiveToken ||
            principal.RunLevel != AdministratorTaskSpec.RunLevelHighest)
        {
            reason = "작업 보안 주체가 현재 사용자나 최고 권한 실행과 일치하지 않습니다.";
            return false;
        }
        TaskSettingsDefinition settings = snapshot.Settings;
        if (settings.Hidden || !settings.AllowDemandStart ||
            !string.Equals(settings.ExecutionTimeLimit, "PT0S", StringComparison.OrdinalIgnoreCase) ||
            settings.DisallowStartIfOnBatteries || settings.StopIfGoingOnBatteries ||
            settings.MultipleInstances != AdministratorTaskSpec.MultipleInstancesParallel)
        {
            reason = "작업 설정이 NKExplorer 관리자 작업과 다릅니다.";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    internal static AdministratorTaskStatus Classify(TaskDefinitionSnapshot? snapshot, AdministratorTaskSpec spec)
    {
        if (!spec.IsStructurallyValid(out string invalid)) return new AdministratorTaskStatus(AdministratorTaskState.Error, invalid);
        if (snapshot is null) return new AdministratorTaskStatus(AdministratorTaskState.Missing, MissingMessage);
        if (!IsOwned(snapshot, spec, out string reason))
            return new AdministratorTaskStatus(AdministratorTaskState.Conflict, ConflictMessage + " " + reason);
        if (!snapshot.Settings.Enabled)
            return new AdministratorTaskStatus(AdministratorTaskState.Disabled, DisabledMessage);
        return new AdministratorTaskStatus(AdministratorTaskState.Current, CurrentMessage);
    }

    internal static (AdministratorTaskState State, string Message) ClassifyComFailure(COMException error)
    {
        int hr = error.HResult;
        if (hr == unchecked((int)0x80070005))
            return (AdministratorTaskState.Unavailable, "작업 스케줄러에 접근할 수 없습니다(권한 거부).");
        if (hr is unchecked((int)0x80070422) or unchecked((int)0x80070424) or unchecked((int)0x800706BA) or unchecked((int)0x800706BE))
            return (AdministratorTaskState.Unavailable, "작업 스케줄러 서비스가 중지되었거나 사용할 수 없습니다.");
        return (AdministratorTaskState.Error, "등록된 작업 상태를 확인할 수 없습니다: " + error.Message);
    }

    internal static string BuildTaskSddl(string userSid) =>
        "O:BAD:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;FR;;;" + userSid + ")";

    private static bool PathEquals(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}

/// <summary>Facts about whether the running executable is the protected installed copy.</summary>
internal sealed record InstallationInfo(bool IsInstalled, string FixedDirectory, string ExecutablePath, string UserSid,
    string? Problem, string? ShellUserSid)
{
    internal const string ProductRegistryKey = @"Software\NyanKatSoft\NKExplorer";
    internal const string InstallPathValue = "InstallPath";
    internal const string StandaloneMessage = "Standalone 버전에서는 관리자 작업 바로가기를 만들 수 없습니다.";

    internal static string ProgramFilesDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NKExplorer");

    internal bool MatchesInteractiveSession =>
        !string.IsNullOrEmpty(ShellUserSid) && string.Equals(ShellUserSid, UserSid, StringComparison.OrdinalIgnoreCase);

    internal static InstallationInfo Detect() =>
        Detect(Environment.ProcessPath, ReadRegisteredInstallPath(), ProgramFilesDirectory, CurrentUserSid(), GetShellUserSid());

    /// <summary>Testable detection with every environment fact supplied explicitly.</summary>
    internal static InstallationInfo Detect(string? processPath, string? registeredInstallPath, string fixedDirectory,
        string? userSid, string? shellUserSid = null)
    {
        string fixedPath = Normalize(fixedDirectory) ?? fixedDirectory ?? string.Empty;
        string executable = string.IsNullOrEmpty(fixedPath) ? string.Empty : Path.Combine(fixedPath, "NKExplorer.exe");
        string? problem = null;
        if (!string.IsNullOrEmpty(fixedPath) && string.IsNullOrEmpty(registeredInstallPath))
            problem = StandaloneMessage;
        else if (string.IsNullOrEmpty(userSid) || !AdministratorTaskSpec.IsSid(userSid))
            problem = "현재 Windows 사용자 SID를 확인할 수 없어 관리자 작업을 사용할 수 없습니다.";
        else if (registeredInstallPath is null || !PathEquals(registeredInstallPath, fixedPath))
            problem = StandaloneMessage;
        else if (string.IsNullOrEmpty(fixedPath) || processPath is null || !PathEquals(processPath, executable))
            problem = "설치된 NKExplorer.exe에서 실행할 때만 관리자 작업을 사용할 수 있습니다.";
        else if (!File.Exists(executable))
            problem = "설치된 NKExplorer.exe를 찾을 수 없습니다.";
        return new InstallationInfo(problem is null, fixedPath, executable, userSid ?? string.Empty, problem, shellUserSid);
    }

    internal static string? ReadRegisteredInstallPath()
    {
        try
        {
            using RegistryKey? baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? key = baseKey.OpenSubKey(ProductRegistryKey);
            return key?.GetValue(InstallPathValue) as string;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException
            or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? CurrentUserSid()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException
            or InvalidOperationException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The SID of the interactive user who owns the desktop shell window.</summary>
    private static string? GetShellUserSid()
    {
        IntPtr shellWindow = GetShellWindow();
        if (shellWindow == IntPtr.Zero) return null;
        _ = GetWindowThreadProcessId(shellWindow, out uint processId);
        if (processId == 0) return null;
        IntPtr process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(process, TokenQuery, out IntPtr token)) return null;
            try
            {
                _ = GetTokenInformation(token, TokenUser, IntPtr.Zero, 0, out uint length);
                if (length == 0) return null;
                IntPtr buffer = Marshal.AllocHGlobal((int)length);
                try
                {
                    if (!GetTokenInformation(token, TokenUser, buffer, length, out _)) return null;
                    IntPtr sid = Marshal.ReadIntPtr(buffer);
                    if (sid == IntPtr.Zero) return null;
                    return new SecurityIdentifier(sid).Value;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    private static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        { return null; }
    }

    private static bool PathEquals(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenUser = 1;

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, IntPtr information,
        uint length, out uint returnLength);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>Ownership records for registered tasks under the protected product key.</summary>
internal static class AdministratorTaskRegistry
{
    private static string SubKeyFor(string sid) => InstallationInfo.ProductRegistryKey + @"\Tasks\" + sid;

    internal static void SaveOwnedTask(AdministratorTaskSpec spec)
    {
        using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey key = baseKey.CreateSubKey(SubKeyFor(spec.UserSid));
        key.SetValue("TaskName", spec.TaskName);
        key.SetValue("ExecutablePath", spec.ExecutablePath);
        key.SetValue("Arguments", spec.Arguments);
        key.SetValue("ProductId", spec.ProductId);
    }

    internal static void RemoveOwnedTask(string sid)
    {
        using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        baseKey.DeleteSubKeyTree(SubKeyFor(sid), throwOnMissingSubKey: false);
    }
}

/// <summary>
/// Windows Task Scheduler 2.0 implementation backed by the Schedule.Service COM
/// object. Every call runs on a dedicated STA thread; no interface accepts an
/// arbitrary executable path or arguments.
/// </summary>
internal sealed class WindowsAdministratorTaskService : IAdministratorTaskService
{
    private const uint TaskCreate = 2;
    private const uint TaskUpdate = 4;
    private const uint TaskDontAddPrincipalAce = 0x10;

    public AdministratorTaskStatus GetStatus(AdministratorTaskSpec spec)
    {
        if (!spec.MatchesInstallation(InstallationInfo.Detect(), out string reason))
            return new AdministratorTaskStatus(AdministratorTaskState.Error, reason);
        try
        {
            return OnSta(() =>
            {
                object? service = null;
                object? root = null;
                try
                {
                    service = Connect();
                    root = ((dynamic)service).GetFolder("\\");
                    return TaskDefinitionRules.Classify(ReadSnapshot((dynamic)root, ShortName(spec.TaskName)), spec);
                }
                finally
                {
                    Release(root);
                    Release(service);
                }
            });
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return FromFailure(exception);
        }
    }

    public AdministratorTaskResult Register(AdministratorTaskSpec spec)
    {
        if (!spec.MatchesInstallation(InstallationInfo.Detect(), out string reason))
            return new AdministratorTaskResult(false, reason, 3);
        if (!AdministratorLaunch.IsCurrentProcessElevated())
            return new AdministratorTaskResult(false, "관리자 권한으로 실행할 때만 작업을 등록할 수 있습니다.", 4);
        try { return OnSta(() => RegisterCore(spec)); }
        catch (Exception exception) when (IsExpected(exception))
        {
            return new AdministratorTaskResult(false, "관리자 작업을 등록하지 못했습니다: " + exception.Message, 6);
        }
    }

    private static AdministratorTaskResult RegisterCore(AdministratorTaskSpec spec)
    {
        object? service = null, root = null, definition = null;
        try
        {
            service = Connect();
            root = ((dynamic)service).GetFolder("\\");
            string name = ShortName(spec.TaskName);
            TaskDefinitionSnapshot? existing = ReadSnapshot((dynamic)root, name);
            bool created = existing is null;
            if (!created && !TaskDefinitionRules.IsOwned(existing!, spec, out string conflict))
                return new AdministratorTaskResult(false, TaskDefinitionRules.ConflictMessage + " " + conflict, 5);

            definition = (object)((dynamic)service).NewTask(0);
            dynamic def = definition;
            def.RegistrationInfo.Description = "NKExplorer 관리자 실행 작업";
            def.RegistrationInfo.Author = "NyanKatSoft";
            def.Principal.UserId = spec.UserSid;
            def.Principal.LogonType = AdministratorTaskSpec.LogonInteractiveToken;
            def.Principal.RunLevel = AdministratorTaskSpec.RunLevelHighest;
            def.Settings.Enabled = true;
            def.Settings.Hidden = false;
            def.Settings.AllowDemandStart = true;
            def.Settings.ExecutionTimeLimit = "PT0S";
            def.Settings.DisallowStartIfOnBatteries = false;
            def.Settings.StopIfGoingOnBatteries = false;
            def.Settings.MultipleInstances = AdministratorTaskSpec.MultipleInstancesParallel;
            def.Triggers.Clear();
            def.Actions.Clear();
            object? action = null;
            try
            {
                action = (object)def.Actions.Create(0);
                dynamic exec = action;
                exec.Path = spec.ExecutablePath;
                exec.Arguments = spec.Arguments;
                exec.WorkingDirectory = spec.WorkingDirectory;
            }
            finally { Release(action); }

            string sddl = TaskDefinitionRules.BuildTaskSddl(spec.UserSid);
            uint flags = (created ? TaskCreate : TaskUpdate) | TaskDontAddPrincipalAce;
            bool registeredByUs = false;
            try
            {
                object? registered = null;
                try
                {
                    registered = (object)((dynamic)root).RegisterTaskDefinition(name, definition, flags,
                        spec.UserSid, null, AdministratorTaskSpec.LogonInteractiveToken, sddl);
                    registeredByUs = created;
                }
                finally { Release(registered); }

                TaskDefinitionSnapshot? after = ReadSnapshot((dynamic)root, name);
                if (after is null)
                    throw new InvalidOperationException("등록된 작업 정의가 예상과 다릅니다. 작업을 읽을 수 없습니다.");
                if (!TaskDefinitionRules.IsOwned(after, spec, out string why) || !after.Settings.Enabled)
                    throw new InvalidOperationException("등록된 작업 정의가 예상과 다릅니다. " + why);
                try { AdministratorTaskRegistry.SaveOwnedTask(spec); }
                catch (Exception recordError) when (IsExpected(recordError))
                {
                    if (registeredByUs)
                    {
                        try { ((dynamic)root).DeleteTask(name, 0); } catch (Exception) { }
                    }
                    return new AdministratorTaskResult(false, "관리자 작업 소유 기록을 저장하지 못했습니다: " + recordError.Message, 6);
                }
                return new AdministratorTaskResult(true, created ? "관리자 실행 작업을 등록했습니다." : "관리자 실행 작업을 갱신했습니다.");
            }
            catch (Exception exception) when (IsExpected(exception) || exception is InvalidOperationException)
            {
                if (registeredByUs)
                {
                    try { ((dynamic)root).DeleteTask(name, 0); } catch (Exception) { }
                }
                return new AdministratorTaskResult(false, "관리자 작업을 등록하지 못했습니다: " + exception.Message, 6);
            }
        }
        finally
        {
            Release(definition);
            Release(root);
            Release(service);
        }
    }

    public AdministratorTaskResult Run(AdministratorTaskSpec spec)
    {
        if (!spec.MatchesInstallation(InstallationInfo.Detect(), out string reason))
            return new AdministratorTaskResult(false, reason, 3);
        try
        {
            return OnSta(() =>
            {
                object? service = null, root = null, task = null, running = null;
                try
                {
                    service = Connect();
                    root = ((dynamic)service).GetFolder("\\");
                    string name = ShortName(spec.TaskName);
                    AdministratorTaskStatus status = TaskDefinitionRules.Classify(ReadSnapshot((dynamic)root, name), spec);
                    if (status.State != AdministratorTaskState.Current)
                    {
                        int exit = status.State switch
                        {
                            AdministratorTaskState.Missing => 3,
                            AdministratorTaskState.Disabled => 4,
                            AdministratorTaskState.Conflict => 5,
                            _ => 6
                        };
                        return new AdministratorTaskResult(false, status.Message, exit);
                    }
                    task = (object)((dynamic)root).GetTask(name);
                    running = (object)((dynamic)task).Run(null);
                    return new AdministratorTaskResult(true, "관리자 권한으로 NKExplorer를 시작했습니다.");
                }
                finally
                {
                    Release(running);
                    Release(task);
                    Release(root);
                    Release(service);
                }
            });
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return new AdministratorTaskResult(false, "관리자 작업을 시작하지 못했습니다: " + exception.Message, 6);
        }
    }

    public AdministratorTaskResult Unregister(AdministratorTaskSpec spec)
    {
        if (!spec.MatchesInstallation(InstallationInfo.Detect(), out string reason))
            return new AdministratorTaskResult(false, reason, 3);
        if (!AdministratorLaunch.IsCurrentProcessElevated())
            return new AdministratorTaskResult(false, "관리자 권한으로 실행할 때만 작업을 정리할 수 있습니다.", 4);
        try
        {
            return OnSta(() =>
            {
                object? service = null, root = null;
                try
                {
                    service = Connect();
                    root = ((dynamic)service).GetFolder("\\");
                    string name = ShortName(spec.TaskName);
                    TaskDefinitionSnapshot? snapshot = ReadSnapshot((dynamic)root, name);
                    if (snapshot is not null)
                    {
                        if (!TaskDefinitionRules.IsOwned(snapshot, spec, out string conflict))
                            return new AdministratorTaskResult(false, TaskDefinitionRules.ConflictMessage + " " + conflict, 5);
                        ((dynamic)root).DeleteTask(name, 0);
                    }
                    AdministratorTaskRegistry.RemoveOwnedTask(spec.UserSid);
                    return new AdministratorTaskResult(true, "관리자 실행 작업을 정리했습니다.");
                }
                finally
                {
                    Release(root);
                    Release(service);
                }
            });
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return new AdministratorTaskResult(false, "관리자 작업을 정리하지 못했습니다: " + exception.Message, 6);
        }
    }

    private static TaskDefinitionSnapshot? ReadSnapshot(dynamic root, string shortName)
    {
        object? taskObject = null;
        try
        {
            try { taskObject = (object)root.GetTask(shortName); }
            catch (COMException missing) when (missing.HResult == unchecked((int)0x80070002))
            {
                return null;
            }
            dynamic task = taskObject;
            dynamic def = task.Definition;
            var actions = new List<TaskActionDefinition>();
            int actionCount = (int)def.Actions.Count;
            for (int index = 1; index <= actionCount; index++)
            {
                dynamic action = def.Actions.Item(index);
                int type = (int)action.Type;
                actions.Add(new TaskActionDefinition(type == 0 ? "Exec" : type.ToString(),
                    (string?)action.Path ?? string.Empty,
                    (string?)action.Arguments ?? string.Empty,
                    (string?)action.WorkingDirectory ?? string.Empty));
            }
            dynamic principal = def.Principal;
            dynamic settings = def.Settings;
            string name = (string?)task.Name ?? shortName;
            return new TaskDefinitionSnapshot(name, actions, (int)def.Triggers.Count,
                new TaskPrincipalDefinition((string?)principal.UserId, (string?)principal.GroupId,
                    (int)principal.LogonType, (int)principal.RunLevel),
                new TaskSettingsDefinition((bool)settings.Enabled, (bool)settings.Hidden,
                    (string?)settings.ExecutionTimeLimit ?? string.Empty,
                    (bool)settings.DisallowStartIfOnBatteries, (bool)settings.StopIfGoingOnBatteries,
                    (int)settings.MultipleInstances, (bool)settings.AllowDemandStart));
        }
        finally { Release(taskObject); }
    }

    private static object Connect()
    {
        Type type = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("Windows 작업 스케줄러 COM을 찾을 수 없습니다.");
        object service = Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Windows 작업 스케줄러에 연결할 수 없습니다.");
        try { ((dynamic)service).Connect(); }
        catch
        {
            Release(service);
            throw;
        }
        return service;
    }

    private static string ShortName(string taskName) => taskName.TrimStart('\\');

    private static AdministratorTaskStatus FromFailure(Exception exception) =>
        exception is COMException com
            ? new AdministratorTaskStatus(TaskDefinitionRules.ClassifyComFailure(com).State,
                TaskDefinitionRules.ClassifyComFailure(com).Message)
            : new AdministratorTaskStatus(AdministratorTaskState.Error, "등록된 작업 상태를 확인할 수 없습니다: " + exception.Message);

    private static bool IsExpected(Exception exception) =>
        exception is COMException or InvalidOperationException or UnauthorizedAccessException
            or System.Security.SecurityException or ArgumentException or IOException
            or System.Reflection.TargetInvocationException or System.Runtime.InteropServices.InvalidComObjectException
            or PlatformNotSupportedException or NotSupportedException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    private static void Release(object? value)
    {
        if (value is null || !Marshal.IsComObject(value)) return;
        try { Marshal.FinalReleaseComObject(value); }
        catch (Exception) { }
    }

    private static T OnSta<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return action();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.TrySetResult(action()); }
            catch (Exception error) { completion.TrySetException(error); }
        }) { IsBackground = true, Name = "NKExplorer administrator task" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.GetAwaiter().GetResult();
    }
}
