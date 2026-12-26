using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NKExplorer.Shell;

/// <summary>Opens a single item's native properties sheet without blocking the UI thread.</summary>
internal static class WindowsProperties
{
    internal static Task ShowAsync(string path, IntPtr owner) => ShowAsync(path, owner, Show);

    // The injected action lets tests verify the target and apartment without opening a dialog.
    internal static Task ShowAsync(string path, IntPtr owner, Action<string, IntPtr> show)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(show);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                int result = CoInitializeEx(IntPtr.Zero, 0x2 | 0x4); // STA | disable OLE1 DDE
                Marshal.ThrowExceptionForHR(result);
                try { show(path, owner); }
                finally { CoUninitialize(); }
                completion.TrySetResult();
            }
            catch (Exception exception) { completion.TrySetException(exception); }
        }) { IsBackground = true, Name = "NKExplorer properties" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    internal static void Show(string path, IntPtr owner)
    {
        var info = new NativeShell.ShellExecuteInfo
        {
            Size = (uint)Marshal.SizeOf<NativeShell.ShellExecuteInfo>(),
            Mask = 0x0000000C | 0x00000100, // INVOKEIDLIST | NOASYNC
            Window = owner,
            Verb = "properties",
            File = path,
            Show = 1
        };
        if (!NativeShell.ShellExecuteEx(ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
}
