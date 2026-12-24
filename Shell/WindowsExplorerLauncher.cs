using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NKExplorer.Shell;

/// <summary>
/// Opens a folder with the Windows shell's "explore" verb. The call runs on a
/// dedicated STA worker and the UI only waits for a bounded response.
/// </summary>
internal static class WindowsExplorerLauncher
{
    private const uint SeeMaskNoAsync = 0x00000100;
    private const uint SeeMaskFlagNoUi = 0x00000400;
    private const int SwShowNormal = 1;
    private const uint CoinitApartmentThreaded = 0x2;
    private const uint CoinitDisableOle1Dde = 0x4;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
    private static readonly object stateLock = new();
    private static bool executing;

    /// <summary>True while the single native request is still in flight.</summary>
    internal static bool IsExecuting
    {
        get { lock (stateLock) return executing; }
    }

    /// <summary>Validates one absolute folder path without changing its trailing separator.</summary>
    internal static string ValidateFolderPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path) ||
            path.IndexOfAny(['"', '\0', '\r', '\n']) >= 0)
            throw new ArgumentException("올바른 폴더 경로가 아닙니다.", nameof(path));
        return path;
    }

    /// <summary>Opens the folder in Windows Explorer without blocking the UI indefinitely.</summary>
    internal static Task OpenAsync(string path) => OpenAsync(path, ExploreWithShell, DefaultTimeout);

    /// <summary>Test seam: replaces the native call while keeping STA and error handling.</summary>
    internal static Task OpenAsync(string path, Action<string> explore) =>
        OpenAsync(path, explore, DefaultTimeout);

    internal static Task OpenAsync(string path, Action<string> explore, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(explore);
        string validated = ValidateFolderPath(path);
        lock (stateLock)
        {
            if (executing)
                return Task.FromException(new InvalidOperationException("이전 탐색기 요청이 아직 처리 중입니다."));
            executing = true;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Exception? failure = null;
            try
            {
                int result = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded | CoinitDisableOle1Dde);
                bool uninitialize = result is 0 or 1; // S_OK or S_FALSE
                if (!uninitialize) Marshal.ThrowExceptionForHR(result);
                try
                {
                    explore(validated);
                }
                finally
                {
                    if (uninitialize) CoUninitialize();
                }
            }
            catch (Exception error)
            {
                failure = error;
            }

            // Release the guard before completing the task so an awaited caller can
            // immediately start a new request.
            lock (stateLock) executing = false;
            if (failure is null) completion.TrySetResult(true);
            else completion.TrySetException(failure);
        }) { IsBackground = true, Name = "NKExplorer explorer launch" };
        try
        {
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch
        {
            lock (stateLock) executing = false;
            throw;
        }
        return AwaitWithTimeoutAsync(completion.Task, timeout);
    }

    private static async Task AwaitWithTimeoutAsync(Task task, TimeSpan timeout)
    {
        try
        {
            await task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Observe any later completion so a delayed native failure is not raised
            // as an unobserved task exception.
            _ = task.ContinueWith(completed => _ = completed.Exception,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private static void ExploreWithShell(string path)
    {
        ShellExecuteInfo info = CreateExecuteInfo(path);
        if (!ShellExecuteExW(ref info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    /// <summary>Builds the native request for one validated folder.</summary>
    internal static ShellExecuteInfo CreateExecuteInfo(string path)
    {
        string validated = ValidateFolderPath(path);
        return new ShellExecuteInfo
        {
            cbSize = (uint)Marshal.SizeOf<ShellExecuteInfo>(),
            fMask = SeeMaskNoAsync | SeeMaskFlagNoUi,
            hwnd = IntPtr.Zero,
            lpVerb = "explore",
            lpFile = validated,
            nShow = SwShowNormal
        };
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct ShellExecuteInfo
    {
        internal uint cbSize;
        internal uint fMask;
        internal IntPtr hwnd;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? lpFile;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? lpDirectory;
        internal int nShow;
        internal IntPtr hInstApp;
        internal IntPtr lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? lpClass;
        internal IntPtr hkeyClass;
        internal uint dwHotKey;
        internal IntPtr hIconOrMonitor;
        internal IntPtr hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo executeInfo);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint concurrencyModel);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
}
