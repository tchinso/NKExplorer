using System;
using System.Runtime.InteropServices;

namespace NKExplorer.FrameworkShellFixture
{
    [ComVisible(true), Guid("000214E8-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellExtInit
    {
        [PreserveSig] int Initialize(IntPtr folder, IntPtr dataObject, IntPtr key);
    }

    [ComVisible(true), Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(IntPtr info);
        [PreserveSig] int GetCommandString(UIntPtr command, uint type, IntPtr reserved, IntPtr name, uint maxLength);
    }

    [ComVisible(true), Guid("F826F09C-A6AD-49D5-BDC9-7A7F5EDE3B37"), ClassInterface(ClassInterfaceType.None)]
    public sealed class FrameworkContextMenu : IShellExtInit, IContextMenu
    {
        public int Initialize(IntPtr folder, IntPtr dataObject, IntPtr key) { return 0; }

        public int QueryContextMenu(IntPtr menu, uint index, uint first, uint last, uint flags)
        {
            if ((flags & 1) != 0) return 0;
            return InsertMenu(menu, index, 0x400, (UIntPtr)first, "NKExplorer Framework 확장 테스트") ? 1 : Marshal.GetHRForLastWin32Error();
        }

        public int InvokeCommand(IntPtr info) { return 0; }

        public int GetCommandString(UIntPtr command, uint type, IntPtr reserved, IntPtr name, uint maxLength)
        {
            if (type != 4 || command.ToUInt64() != 0 || maxLength == 0) return unchecked((int)0x80004001);
            char[] text = ("nkframeworktest\0").ToCharArray();
            Marshal.Copy(text, 0, name, Math.Min(text.Length, checked((int)maxLength)));
            return 0;
        }

        [DllImport("user32.dll", EntryPoint = "InsertMenuW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InsertMenu(IntPtr menu, uint position, uint flags, UIntPtr command, string text);
    }
}
