using System;
using System.Runtime.InteropServices;
using System.Text;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        try { return Run(); }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static int Run()
    {
        System.Windows.Forms.Application.OleRequired();
        Guid clsid = new Guid("F826F09C-A6AD-49D5-BDC9-7A7F5EDE3B37");
        Guid iid = new Guid("000214E4-0000-0000-C000-000000000046");
        Marshal.ThrowExceptionForHR(CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr instance));
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) throw new InvalidOperationException("Could not create a native menu.");
        try
        {
            IntPtr vtable = Marshal.ReadIntPtr(instance);
            IntPtr method = Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size);
            var query = (QueryMenu)Marshal.GetDelegateForFunctionPointer(method, typeof(QueryMenu));
            int result = query(instance, menu, 0, 1, 32767, 0);
            var label = new StringBuilder(128);
            if (result != 1 || GetMenuString(menu, 0, label, label.Capacity, 0x400) == 0 ||
                label.ToString() != "NKExplorer Framework 확장 테스트")
                throw new InvalidOperationException("The Framework COM extension did not add its menu item.");
            Console.WriteLine("PASS Framework COM activation and QueryContextMenu");
            return 0;
        }
        finally { DestroyMenu(menu); Marshal.Release(instance); }
    }

    [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context, ref Guid iid, out IntPtr result);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll", EntryPoint = "GetMenuStringW", CharSet = CharSet.Unicode)]
    private static extern int GetMenuString(IntPtr menu, uint item, StringBuilder text, int capacity, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryMenu(IntPtr self, IntPtr menu, uint index, uint first, uint last, uint flags);
}
