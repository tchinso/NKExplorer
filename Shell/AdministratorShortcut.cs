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

internal enum AdministratorShortcutState { Missing, Current, DifferentTarget, NotAvailable }

internal sealed record AdministratorShortcutStatus(AdministratorShortcutState State, string Message, string? TargetPath = null);

/// <summary>Creates and removes the standard desktop shortcut that asks Windows for elevation.</summary>
internal interface IAdministratorShortcutService
{
    AdministratorShortcutStatus GetStatus();
    AdministratorShortcutResult Create();
    AdministratorShortcutResult Remove();
}

/// <summary>
/// A standard Windows desktop shortcut named "NKExplorer (관리자).lnk" whose target
/// is the deployed NKExplorer.exe and whose link carries the "run as administrator"
/// flag. Launching it goes through the normal Windows consent prompt; it does not
/// register scheduled tasks or bypass UAC. Same-named shortcuts owned by something
/// else are never overwritten or removed.
/// </summary>
internal sealed class DesktopAdministratorShortcut : IAdministratorShortcutService
{
    internal const string ShortcutFileName = "NKExplorer (관리자).lnk";
    private const uint SldfRunAsUser = 0x00002000;

    private readonly string desktopDirectory;
    private readonly string? targetOverride;

    /// <summary>Uses the current user's desktop and the running deployed executable.</summary>
    internal DesktopAdministratorShortcut() : this(null, null) { }

    /// <summary>Test seam: an explicit desktop folder and deployed executable path.</summary>
    internal DesktopAdministratorShortcut(string? desktopDirectory, string? targetOverride)
    {
        this.desktopDirectory = desktopDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        this.targetOverride = targetOverride;
    }

    internal string ShortcutPath => Path.Combine(desktopDirectory, ShortcutFileName);

    public AdministratorShortcutStatus GetStatus()
    {
        if (!TryGetTarget(out string target, out string unavailable))
            return new AdministratorShortcutStatus(AdministratorShortcutState.NotAvailable, unavailable);
        if (!File.Exists(ShortcutPath))
            return new AdministratorShortcutStatus(AdministratorShortcutState.Missing,
                "바탕 화면에 관리자 권한 실행 바로가기가 없습니다. 실행 시 Windows 권한 승인이 필요합니다.");
        try
        {
            string? existing = OnSta(() => ReadTarget(ShortcutPath));
            if (existing is not null && SamePath(existing, target))
                return new AdministratorShortcutStatus(AdministratorShortcutState.Current,
                    "바탕 화면에 관리자 권한 실행 바로가기가 있습니다. 실행할 때 Windows 권한 승인이 필요합니다.", existing);
            return new AdministratorShortcutStatus(AdministratorShortcutState.DifferentTarget,
                existing is null
                    ? "같은 이름의 바로가기를 NKExplorer 바로가기로 확인할 수 없어 건드리지 않습니다."
                    : "같은 이름의 다른 바로가기가 있어 덮어쓰지 않습니다.", existing);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return new AdministratorShortcutStatus(AdministratorShortcutState.DifferentTarget,
                "바로가기 상태를 확인할 수 없습니다: " + exception.Message);
        }
    }

    public AdministratorShortcutResult Create()
    {
        if (!TryGetTarget(out string target, out string unavailable))
            return new AdministratorShortcutResult(AdministratorShortcutOutcome.Failed, unavailable);
        try
        {
            string path = ShortcutPath;
            if (File.Exists(path))
            {
                string? existing = null;
                try { existing = OnSta(() => ReadTarget(path)); }
                catch (Exception exception) when (IsExpected(exception))
                {
                    // An unreadable same-named file is owned by someone else as far as
                    // we can prove; never overwrite or delete it.
                }
                if (existing is not null && SamePath(existing, target))
                    return new AdministratorShortcutResult(AdministratorShortcutOutcome.AlreadyExists,
                        "바탕 화면에 NKExplorer 관리자 권한 실행 바로가기가 이미 있습니다.", path);
                return new AdministratorShortcutResult(AdministratorShortcutOutcome.Conflict,
                    "바탕 화면에 같은 이름의 다른 바로가기나 파일이 있어 덮어쓰지 않았습니다.", path);
            }

            Directory.CreateDirectory(desktopDirectory);
            OnSta(() =>
            {
                WriteShortcut(path, target);
                return true;
            });
            return new AdministratorShortcutResult(AdministratorShortcutOutcome.Created,
                "바탕 화면에 'NKExplorer (관리자)' 바로가기를 만들었습니다. 실행할 때 Windows 권한 승인이 필요합니다.", path);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return new AdministratorShortcutResult(AdministratorShortcutOutcome.Failed,
                "관리자 권한 실행 바로가기를 만들지 못했습니다: " + exception.Message);
        }
    }

    public AdministratorShortcutResult Remove()
    {
        string path = ShortcutPath;
        if (!File.Exists(path))
            return new AdministratorShortcutResult(AdministratorShortcutOutcome.NotFound,
                "제거할 관리자 권한 실행 바로가기가 없습니다.");
        try
        {
            if (!TryGetTarget(out string target, out _)) target = string.Empty;
            string? existing = OnSta(() => ReadTarget(path));
            if (target.Length == 0 || existing is null || !SamePath(existing, target))
                return new AdministratorShortcutResult(AdministratorShortcutOutcome.Conflict,
                    "NKExplorer의 관리자 권한 실행 바로가기가 아니어서 삭제하지 않았습니다.", path);
            File.Delete(path);
            return new AdministratorShortcutResult(AdministratorShortcutOutcome.Removed,
                "바탕 화면에서 관리자 권한 실행 바로가기를 제거했습니다.", path);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return new AdministratorShortcutResult(AdministratorShortcutOutcome.Failed,
                "관리자 권한 실행 바로가기를 제거하지 못했습니다: " + exception.Message);
        }
    }

    private bool TryGetTarget(out string target, out string message)
    {
        string? candidate = targetOverride ?? Environment.ProcessPath;
        target = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            message = "실행 파일 경로를 확인할 수 없어 바로가기를 만들 수 없습니다.";
            return false;
        }
        string fileName = Path.GetFileName(candidate);
        if (!string.Equals(fileName, "NKExplorer.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate))
        {
            message = "개발 실행(또는 dotnet 호스트)에서는 관리자 권한 실행 바로가기를 찾을 수 없습니다. 배포된 NKExplorer.exe에서 실행하세요.";
            return false;
        }
        target = Path.GetFullPath(candidate);
        message = string.Empty;
        return true;
    }

    private static bool SamePath(string first, string second)
    {
        try
        {
            return string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsExpected(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or COMException or InvalidOperationException or ArgumentException or OverflowException
            or PlatformNotSupportedException or NotSupportedException;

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

    private static void WriteShortcut(string path, string target)
    {
        Type shellLinkType = Type.GetTypeFromCLSID(ShellLinkClassId)
            ?? throw new InvalidOperationException("Windows 셸 바로가기 COM 형식을 찾을 수 없습니다.");
        object? instance = null;
        try
        {
            instance = Activator.CreateInstance(shellLinkType)
                ?? throw new InvalidOperationException("Windows 셸 바로가기를 만들 수 없습니다.");
            var link = (IShellLinkW)instance;
            link.SetPath(target);
            link.SetWorkingDirectory(Path.GetDirectoryName(target) ?? string.Empty);
            link.SetDescription("NKExplorer (관리자)");
            link.SetIconLocation(target, 0);
            var dataList = (IShellLinkDataList)instance;
            dataList.GetFlags(out uint flags);
            dataList.SetFlags(flags | SldfRunAsUser);
            ((IPersistFile)instance).Save(path, true);
        }
        finally
        {
            if (instance is not null) Marshal.FinalReleaseComObject(instance);
        }
    }

    private static string? ReadTarget(string path)
    {
        Type shellLinkType = Type.GetTypeFromCLSID(ShellLinkClassId)
            ?? throw new InvalidOperationException("Windows 셸 바로가기 COM 형식을 찾을 수 없습니다.");
        object? instance = null;
        try
        {
            instance = Activator.CreateInstance(shellLinkType);
            if (instance is null) return null;
            ((IPersistFile)instance).Load(path, 0);
            var buffer = new StringBuilder(1024);
            ((IShellLinkW)instance).GetPath(buffer, buffer.Capacity, IntPtr.Zero, 0);
            string target = buffer.ToString();
            return target.Length == 0 ? null : target;
        }
        finally
        {
            if (instance is not null) Marshal.FinalReleaseComObject(instance);
        }
    }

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
