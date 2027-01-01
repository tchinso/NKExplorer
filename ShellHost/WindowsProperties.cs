using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NKExplorer.Shell;

internal static class WindowsProperties
{
    internal static void Show(string path, IntPtr owner)
    {
        var info = new NativeShell.ShellExecuteInfo
        {
            Size = (uint)Marshal.SizeOf<NativeShell.ShellExecuteInfo>(),
            Mask = 0x0000000C | 0x00000100,
            Window = owner,
            Verb = "properties",
            File = path,
            Show = 1
        };
        if (!NativeShell.ShellExecuteEx(ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
