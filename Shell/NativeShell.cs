using System.Runtime.InteropServices;

namespace NKExplorer.Shell;

// Only the Windows shell boundary is kept here. PIDLs are owned by the caller;
// child PIDLs returned by SHBindToParent point into those owned allocations.
internal static class NativeShell
{
    internal const uint FirstCommand = 1;
    internal const uint LastCommand = 0x7fff;
    internal const uint DefaultOnly = 0x00000001;
    internal const uint ExtendedVerbs = 0x00000100;
    internal const uint UnicodeVerb = 0x00000004;
    internal const uint MenuItemState = 0x00000001;
    internal const uint MenuItemId = 0x00000002;
    internal const uint MenuItemSubmenu = 0x00000004;
    internal const uint MenuItemType = 0x00000100;
    internal const uint MenuItemString = 0x00000040;
    internal const uint Separator = 0x00000800;
    internal const uint Disabled = 0x00000003;
    internal const uint Checked = 0x00000008;
    internal const int InitMenuPopup = 0x0117;
    internal const int DrawItem = 0x002B;
    internal const int MeasureItem = 0x002C;
    internal const int MenuCharacter = 0x0120;
    internal const uint InvokeUnicode = 0x00004000;
    internal const uint InvokePoint = 0x20000000;
    internal const int WmNull = 0x0000;
    internal const int WmCancelMode = 0x001F;

    [DllImport("user32.dll", ExactSpelling = true)]
    internal static extern short GetAsyncKeyState(int key);

    internal static readonly Guid ShellFolderId = new("000214E6-0000-0000-C000-000000000046");
    internal static readonly Guid ContextMenuId = new("000214E4-0000-0000-C000-000000000046");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int SHParseDisplayName(
        string name, IntPtr bindingContext, out IntPtr itemIdList,
        uint attributes, out uint resultAttributes);

    [DllImport("shell32.dll", ExactSpelling = true)]
    internal static extern int SHBindToParent(
        IntPtr itemIdList, in Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IShellFolder parent,
        out IntPtr childItemIdList);

    [DllImport("shell32.dll", ExactSpelling = true)]
    internal static extern int SHBindToObject(
        IntPtr parent, IntPtr itemIdList, IntPtr bindingContext,
        in Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out IShellFolder folder);

    [DllImport("shell32.dll", ExactSpelling = true)]
    internal static extern IntPtr ILFindLastID(IntPtr itemIdList);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    internal static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", ExactSpelling = true)]
    internal static extern int GetMenuItemCount(IntPtr menu);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    internal static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr parameters);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool PostMessage(IntPtr window, uint message, IntPtr parameter, IntPtr value);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EndMenu();

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr command, string text);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool RemoveMenu(IntPtr menu, uint item, uint flags);

    [DllImport("shell32.dll", EntryPoint = "ShellExecuteExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ShellExecuteEx(ref ShellExecuteInfo info);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct ShellExecuteInfo
    {
        internal uint Size;
        internal uint Mask;
        internal IntPtr Window;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? Verb;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? File;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? Parameters;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? Directory;
        internal int Show;
        internal IntPtr Instance;
        internal IntPtr IdList;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? Class;
        internal IntPtr ClassKey;
        internal uint HotKey;
        internal IntPtr Icon;
        internal IntPtr Process;
    }

    [DllImport("user32.dll", EntryPoint = "GetMenuItemInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetMenuItemInfo(
        IntPtr menu, uint item, [MarshalAs(UnmanagedType.Bool)] bool byPosition,
        ref MenuItemInfo information);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct MenuItemInfo
    {
        internal uint Size;
        internal uint Mask;
        internal uint Type;
        internal uint State;
        internal uint Id;
        internal IntPtr Submenu;
        internal IntPtr CheckedBitmap;
        internal IntPtr UncheckedBitmap;
        internal UIntPtr ItemData;
        internal IntPtr Text;
        internal uint TextLength;
        internal IntPtr ItemBitmap;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Point
    {
        internal int X;
        internal int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct InvokeCommandInfo
    {
        internal uint Size;
        internal uint Mask;
        internal IntPtr Window;
        internal IntPtr Verb;
        internal IntPtr Parameters;
        internal IntPtr Directory;
        internal int Show;
        internal uint HotKey;
        internal IntPtr Icon;
        internal IntPtr Title;
        internal IntPtr VerbUnicode;
        internal IntPtr ParametersUnicode;
        internal IntPtr DirectoryUnicode;
        internal IntPtr TitleUnicode;
        internal Point InvocationPoint;
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr bindingContext, IntPtr name, IntPtr eaten, IntPtr pidl, IntPtr attributes);
        [PreserveSig] int EnumObjects(IntPtr hwnd, uint flags, IntPtr enumerator);
        [PreserveSig] int BindToObject(IntPtr pidl, IntPtr bindingContext, in Guid id, out IntPtr result);
        [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr bindingContext, in Guid id, out IntPtr result);
        [PreserveSig] int CompareIDs(IntPtr parameter, IntPtr first, IntPtr second);
        [PreserveSig] int CreateViewObject(IntPtr hwnd, in Guid id, out IntPtr result);
        [PreserveSig] int GetAttributesOf(uint count, IntPtr[] pidls, ref uint attributes);
        [PreserveSig] int GetUIObjectOf(IntPtr hwnd, uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] pidls, in Guid id, IntPtr reserved, out IntPtr result);
        [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint flags, IntPtr name);
        [PreserveSig] int SetNameOf(IntPtr hwnd, IntPtr pidl, IntPtr name, uint flags, IntPtr renamedPidl);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeCommandInfo info);
        [PreserveSig] int GetCommandString(UIntPtr command, uint type, IntPtr reserved, IntPtr name, uint maximumLength);
    }

    [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeCommandInfo info);
        [PreserveSig] int GetCommandString(UIntPtr command, uint type, IntPtr reserved, IntPtr name, uint maximumLength);
        [PreserveSig] int HandleMenuMsg(uint message, IntPtr parameter, IntPtr value);
    }

    [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeCommandInfo info);
        [PreserveSig] int GetCommandString(UIntPtr command, uint type, IntPtr reserved, IntPtr name, uint maximumLength);
        [PreserveSig] int HandleMenuMsg(uint message, IntPtr parameter, IntPtr value);
        [PreserveSig] int HandleMenuMsg2(uint message, IntPtr parameter, IntPtr value, out IntPtr result);
    }
}
