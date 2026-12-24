using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace NKExplorer.Shell;

internal enum AdministratorShortcutOutcome
{
    Created,
    AlreadyExists,
    Removed,
    NotFound,
    Conflict,
    Cancelled,
    Failed
}

internal sealed record AdministratorShortcutResult(AdministratorShortcutOutcome Outcome, string Message, string? ShortcutPath = null);

internal enum AdministratorShortcutState
{
    Missing,
    Current,
    Outdated,
    DifferentTarget,
    TaskMissing,
    TaskDisabled,
    TaskConflict,
    TaskUnavailable,
    TaskError,
    NotAvailable
}

internal sealed record AdministratorShortcutStatus(AdministratorShortcutState State, string Message, string? TargetPath = null);

/// <summary>Creates and removes the desktop shortcut that launches the registered elevated task.</summary>
internal interface IAdministratorShortcutService
{
    AdministratorShortcutStatus GetStatus();
    AdministratorShortcutResult Create();
    AdministratorShortcutResult Remove();
}

/// <summary>
/// A desktop shortcut named "NKExplorer (관리자).lnk" that runs the protected
/// installed NKExplorer.exe with the fixed --nk-run-admin-task argument. That
/// command asks the per-user Task Scheduler task registered by Setup to launch
/// the protected installed executable with highest privileges, so the shortcut
/// itself needs no runas flag and shows no UAC prompt. Same-named shortcuts or
/// files owned by anything else are never overwritten or removed.
/// </summary>
internal sealed class DesktopAdministratorShortcut : IAdministratorShortcutService
{
    internal const string ShortcutFileName = "NKExplorer (관리자).lnk";
    internal const string Description = "NKExplorer (관리자)";
    internal const string RunTaskArgument = AdministratorTaskSpec.RunTaskArgument;
    private const uint SldfRunAsUser = 0x00002000;

    private readonly InstallationInfo installation;
    private readonly IAdministratorTaskService tasks;
    private readonly string desktopDirectory;

    internal DesktopAdministratorShortcut(InstallationInfo installation, IAdministratorTaskService tasks,
        string? desktopDirectoryOverride = null)
    {
        this.installation = installation ?? throw new ArgumentNullException(nameof(installation));
        this.tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
        desktopDirectory = desktopDirectoryOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    }

    /// <summary>Uses the running installed executable, real Task Scheduler and current user's desktop.</summary>
    internal static DesktopAdministratorShortcut CreateDefault() =>
        new(InstallationInfo.Detect(), new WindowsAdministratorTaskService());

    internal string ShortcutPath => string.IsNullOrWhiteSpace(desktopDirectory)
        ? string.Empty : Path.Combine(desktopDirectory, ShortcutFileName);

    public AdministratorShortcutStatus GetStatus()
    {
        if (!installation.IsInstalled)
            return new AdministratorShortcutStatus(AdministratorShortcutState.NotAvailable,
                installation.Problem ?? InstallationInfo.StandaloneMessage);
        if (!HasUsableDesktopDirectory())
            return new AdministratorShortcutStatus(AdministratorShortcutState.NotAvailable,
                "바탕 화면 경로를 확인할 수 없어 관리자 바로가기를 사용할 수 없습니다.");

        AdministratorTaskSpec spec = AdministratorTaskSpec.ForInstallation(installation);
        AdministratorTaskStatus taskStatus = tasks.GetStatus(spec);
        if (taskStatus.State != AdministratorTaskState.Current)
            return MapTaskFailure(taskStatus);

        string path = ShortcutPath;
        if (!File.Exists(path))
            return new AdministratorShortcutStatus(AdministratorShortcutState.Missing,
                "관리자 바로가기가 없습니다. '관리자 바로가기 만들기'를 눌러 생성하세요.");
        try
        {
            if (IsReparsePoint(path))
                return new AdministratorShortcutStatus(AdministratorShortcutState.DifferentTarget,
                    "같은 이름의 재분석 지점이 있어 건드리지 않습니다.");
            ShortcutInfo info = OnSta(() => ReadShortcut(path));
            if (MatchesExpected(info))
                return new AdministratorShortcutStatus(AdministratorShortcutState.Current,
                    "관리자 바로가기가 준비되어 있습니다. 실행하면 Windows 승인 없이 관리자 권한으로 NKExplorer가 실행됩니다.",
                    info.TargetPath);
            if (IsLegacyOwned(info))
                return new AdministratorShortcutStatus(AdministratorShortcutState.Outdated,
                    "이전 방식의 바로가기입니다. '관리자 바로가기 만들기'를 눌러 승인 없이 실행되는 바로가기로 교체하세요.",
                    info.TargetPath);
            return new AdministratorShortcutStatus(AdministratorShortcutState.DifferentTarget,
                "같은 이름의 다른 바로가기나 파일이 있어 건드리지 않습니다.", info.TargetPath);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return new AdministratorShortcutStatus(AdministratorShortcutState.DifferentTarget,
                "같은 이름의 바로가기를 NKExplorer 관리자 바로가기로 확인할 수 없어 건드리지 않습니다.");
        }
    }

    public AdministratorShortcutResult Create()
    {
        if (!installation.IsInstalled)
            return Fail(installation.Problem ?? InstallationInfo.StandaloneMessage);
        if (!HasUsableDesktopDirectory())
            return Fail("바탕 화면 경로를 확인할 수 없어 관리자 바로가기를 만들 수 없습니다.");

        AdministratorTaskSpec spec = AdministratorTaskSpec.ForInstallation(installation);
        AdministratorTaskStatus taskStatus = tasks.GetStatus(spec);
        if (taskStatus.State != AdministratorTaskState.Current)
        {
            AdministratorShortcutStatus mapped = MapTaskFailure(taskStatus);
            return Fail(mapped.Message);
        }

        string path = ShortcutPath;
        bool replacingLegacy = false;
        if (File.Exists(path))
        {
            try
            {
                if (IsReparsePoint(path))
                    return Conflict("같은 이름의 재분석 지점이 있어 덮어쓰지 않았습니다.");
                ShortcutInfo info = OnSta(() => ReadShortcut(path));
                if (MatchesExpected(info))
                    return new AdministratorShortcutResult(AdministratorShortcutOutcome.AlreadyExists,
                        "관리자 바로가기가 이미 있습니다.", path);
                if (!IsLegacyOwned(info))
                    return Conflict("같은 이름의 다른 바로가기나 파일이 있어 덮어쓰지 않았습니다.");
                replacingLegacy = true;
            }
            catch (Exception exception) when (IsExpected(exception))
            {
                return Conflict("같은 이름의 파일을 NKExplorer 바로가기로 확인할 수 없어 덮어쓰지 않았습니다.");
            }
        }

        string temporaryPath = Path.Combine(desktopDirectory, $".{ShortcutFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(desktopDirectory);
            OnSta(() =>
            {
                WriteShortcut(temporaryPath, spec);
                return true;
            });
            File.Move(temporaryPath, path, overwrite: replacingLegacy);
            ShortcutInfo written = OnSta(() => ReadShortcut(path));
            if (!MatchesExpected(written))
            {
                try { File.Delete(path); } catch (Exception) { }
                return Fail("만든 바로가기가 예상한 관리자 작업 바로가기와 달라 되돌렸습니다.");
            }
            return new AdministratorShortcutResult(AdministratorShortcutOutcome.Created,
                "관리자 바로가기를 만들었습니다. 실행하면 Windows 승인 없이 관리자 권한으로 NKExplorer가 실행됩니다.", path);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch (Exception) { }
            return Fail("관리자 바로가기를 만들지 못했습니다: " + exception.Message);
        }
    }

    public AdministratorShortcutResult Remove()
    {
        if (ShortcutPath.Length == 0)
            return Fail("바탕 화면 경로를 확인할 수 없습니다.");
        string path = ShortcutPath;
        if (!File.Exists(path))
            return new AdministratorShortcutResult(AdministratorShortcutOutcome.NotFound,
                "제거할 관리자 바로가기가 없습니다.");
        try
        {
            if (IsReparsePoint(path))
                return Conflict("재분석 지점은 삭제하지 않았습니다.");
            ShortcutInfo info;
            try { info = OnSta(() => ReadShortcut(path)); }
            catch (Exception exception) when (IsExpected(exception))
            {
                return Conflict("같은 이름의 파일을 NKExplorer 바로가기로 확인할 수 없어 삭제하지 않았습니다.");
            }
            if (!MatchesExpected(info) && !IsLegacyOwned(info))
                return Conflict("NKExplorer의 관리자 바로가기가 아니어서 삭제하지 않았습니다.");
            File.Delete(path);
            return new AdministratorShortcutResult(AdministratorShortcutOutcome.Removed,
                "관리자 바로가기를 제거했습니다.", path);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return Fail("관리자 바로가기를 제거하지 못했습니다: " + exception.Message);
        }
    }

    private AdministratorShortcutResult Fail(string message) =>
        new(AdministratorShortcutOutcome.Failed, message, ShortcutPath.Length == 0 ? null : ShortcutPath);

    private AdministratorShortcutResult Conflict(string message) =>
        new(AdministratorShortcutOutcome.Conflict, message, ShortcutPath);

    private static AdministratorShortcutStatus MapTaskFailure(AdministratorTaskStatus status) => status.State switch
    {
        AdministratorTaskState.Missing => new AdministratorShortcutStatus(AdministratorShortcutState.TaskMissing, status.Message),
        AdministratorTaskState.Disabled => new AdministratorShortcutStatus(AdministratorShortcutState.TaskDisabled, status.Message),
        AdministratorTaskState.Conflict => new AdministratorShortcutStatus(AdministratorShortcutState.TaskConflict, status.Message),
        AdministratorTaskState.Unavailable => new AdministratorShortcutStatus(AdministratorShortcutState.TaskUnavailable, status.Message),
        _ => new AdministratorShortcutStatus(AdministratorShortcutState.TaskError, status.Message)
    };

    private bool HasUsableDesktopDirectory() =>
        !string.IsNullOrWhiteSpace(desktopDirectory) && Path.IsPathFullyQualified(desktopDirectory);

    private bool MatchesExpected(ShortcutInfo info) =>
        SamePath(info.TargetPath, installation.ExecutablePath) &&
        string.Equals(info.Arguments, RunTaskArgument, StringComparison.Ordinal) &&
        SamePath(info.WorkingDirectory, installation.FixedDirectory) &&
        string.Equals(info.Description, Description, StringComparison.Ordinal) &&
        SamePath(info.IconPath, installation.ExecutablePath) && info.IconIndex == 0 &&
        !info.RunAsAdmin;

    /// <summary>Recognizes only the previous direct-run links created by NKExplorer itself.</summary>
    private bool IsLegacyOwned(ShortcutInfo info)
    {
        if (info.RunAsAdmin == false || !string.Equals(info.Arguments, string.Empty, StringComparison.Ordinal) ||
            !string.Equals(info.Description, Description, StringComparison.Ordinal))
            return false;
        string legacyExecutable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "NKExplorer", "NKExplorer.exe");
        return SamePath(info.TargetPath, installation.ExecutablePath) || SamePath(info.TargetPath, legacyExecutable);
    }

    private static bool SamePath(string? first, string? second)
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

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool IsExpected(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or COMException or InvalidOperationException or ArgumentException or OverflowException
            or PlatformNotSupportedException or NotSupportedException or System.Runtime.InteropServices.InvalidComObjectException
            or System.Reflection.TargetInvocationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    private static T OnSta<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return action();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.TrySetResult(action()); }
            catch (Exception error) { completion.TrySetException(error); }
        }) { IsBackground = true, Name = "NKExplorer administrator shortcut" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.GetAwaiter().GetResult();
    }

    private static void WriteShortcut(string path, AdministratorTaskSpec spec)
    {
        Type shellLinkType = Type.GetTypeFromCLSID(ShellLinkClassId)
            ?? throw new InvalidOperationException("Windows 셸 바로가기 COM 형식을 찾을 수 없습니다.");
        object? instance = null;
        try
        {
            instance = Activator.CreateInstance(shellLinkType)
                ?? throw new InvalidOperationException("Windows 셸 바로가기를 만들 수 없습니다.");
            var link = (IShellLinkW)instance;
            link.SetPath(spec.ExecutablePath);
            link.SetArguments(RunTaskArgument);
            link.SetWorkingDirectory(spec.WorkingDirectory);
            link.SetDescription(Description);
            link.SetIconLocation(spec.ExecutablePath, 0);
            var dataList = (IShellLinkDataList)instance;
            dataList.GetFlags(out uint flags);
            // The task itself runs elevated; the shortcut must not request UAC.
            dataList.SetFlags(flags & ~SldfRunAsUser);
            ((IPersistFile)instance).Save(path, true);
        }
        finally
        {
            if (instance is not null) Marshal.FinalReleaseComObject(instance);
        }
    }

    private static ShortcutInfo ReadShortcut(string path)
    {
        Type shellLinkType = Type.GetTypeFromCLSID(ShellLinkClassId)
            ?? throw new InvalidOperationException("Windows 셸 바로가기 COM 형식을 찾을 수 없습니다.");
        object? instance = null;
        try
        {
            instance = Activator.CreateInstance(shellLinkType)
                ?? throw new InvalidOperationException("Windows 셸 바로가기를 읽을 수 없습니다.");
            ((IPersistFile)instance).Load(path, 0);
            var link = (IShellLinkW)instance;
            var target = new StringBuilder(1024);
            link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
            var arguments = new StringBuilder(1024);
            link.GetArguments(arguments, arguments.Capacity);
            var workingDirectory = new StringBuilder(1024);
            link.GetWorkingDirectory(workingDirectory, workingDirectory.Capacity);
            var description = new StringBuilder(1024);
            link.GetDescription(description, description.Capacity);
            var iconPath = new StringBuilder(1024);
            link.GetIconLocation(iconPath, iconPath.Capacity, out int iconIndex);
            ((IShellLinkDataList)instance).GetFlags(out uint flags);
            return new ShortcutInfo(target.ToString(), arguments.ToString(), workingDirectory.ToString(),
                description.ToString(), iconPath.ToString(), iconIndex, (flags & SldfRunAsUser) != 0);
        }
        finally
        {
            if (instance is not null) Marshal.FinalReleaseComObject(instance);
        }
    }

    internal sealed record ShortcutInfo(string TargetPath, string Arguments, string WorkingDirectory,
        string Description, string IconPath, int IconIndex, bool RunAsAdmin);

    private static readonly Guid ShellLinkClassId = new("00021401-0000-0000-C000-000000000046");

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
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
    private interface IShellLinkDataList
    {
        void AddDataBlock(IntPtr pDataBlock);
        void CopyDataBlockTo(uint dwSig, IntPtr pDataBlock);
        void RemoveDataBlock(uint dwSig);
        void GetFlags(out uint pdwFlags);
        void SetFlags(uint dwFlags);
    }
}
