using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using NKExplorer.Diagnostics;

namespace NKExplorer.Shell;

/// <summary>A short-lived shell menu. All COM access happens on its shell STA thread.</summary>
internal sealed class ShellMenuSession : IDisposable
{
    internal const uint AppPasteCommand = 0x8000;
    private readonly IntPtr owner;
    private readonly Point point;
    private readonly long requestId;
    private readonly List<IntPtr> ownedPidls = [];
    private NativeShell.IShellFolder? ownedFolder;
    private string[]? selection;
    private NativeShell.IContextMenu? contextMenu;
    private IntPtr nativeMenu;

    private ShellMenuSession(IntPtr owner, Point point, long requestId)
    {
        this.owner = owner;
        this.point = point;
        this.requestId = requestId;
    }

    private void Trace(string message) => DebugLog.Event("context-menu-native", $"id={requestId}; {message}");

    internal static ShellMenuSession ForSelection(IntPtr owner, string[] paths, Point point, long requestId = 0, bool defaultOnly = false, bool extendedVerbs = false)
    {
        if (paths.Length == 0)
            throw new ArgumentException("선택한 항목이 없습니다.", nameof(paths));

        // IShellFolder.GetUIObjectOf requires every child to have the same parent.
        string? expectedParent = GetParent(paths[0]);
        if (paths.Skip(1).Any(path => !string.Equals(GetParent(path), expectedParent, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("같은 폴더에 있는 항목만 함께 선택할 수 있습니다.", nameof(paths));

        var session = new ShellMenuSession(owner, point, requestId);
        session.selection = (string[])paths.Clone();
        NativeShell.IShellFolder? parent = null;
        IntPtr contextPointer = IntPtr.Zero;
        try
        {
            foreach (string path in paths)
            {
                session.Trace($"SHParseDisplayName starting; path={path}");
                int hr = NativeShell.SHParseDisplayName(path, IntPtr.Zero, out IntPtr pidl, 0, out _);
                session.Trace($"SHParseDisplayName finished; hr=0x{hr:X8}; pidl=0x{pidl.ToInt64():X}");
                Marshal.ThrowExceptionForHR(hr);
                session.ownedPidls.Add(pidl);
            }

            session.Trace("SHBindToParent starting");
            int bindResult = NativeShell.SHBindToParent(session.ownedPidls[0], NativeShell.ShellFolderId, out parent, out _);
            session.Trace($"SHBindToParent finished; hr=0x{bindResult:X8}");
            Marshal.ThrowExceptionForHR(bindResult);

            IntPtr[] childPidls = session.ownedPidls.Select(NativeShell.ILFindLastID).ToArray();
            session.Trace($"GetUIObjectOf starting; count={childPidls.Length}");
            int menuResult = parent.GetUIObjectOf(owner, (uint)childPidls.Length,
                childPidls, NativeShell.ContextMenuId, IntPtr.Zero, out contextPointer);
            session.Trace($"GetUIObjectOf finished; hr=0x{menuResult:X8}; context=0x{contextPointer.ToInt64():X}");
            Marshal.ThrowExceptionForHR(menuResult);
            DiagnosticObservers.RecordModules($"context menu {requestId} GetUIObjectOf");
            session.ownedFolder = parent;
            parent = null;
            session.Initialize(contextPointer, defaultOnly, extendedVerbs);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
        finally
        {
            if (contextPointer != IntPtr.Zero) Marshal.Release(contextPointer);
            if (parent is not null) Marshal.ReleaseComObject(parent);
        }
    }

    internal static ShellMenuSession ForBackground(IntPtr owner, string directoryPath, Point point, long requestId = 0, bool defaultOnly = false, bool extendedVerbs = false)
    {
        var session = new ShellMenuSession(owner, point, requestId);
        NativeShell.IShellFolder? folder = null;
        IntPtr pidl = IntPtr.Zero;
        IntPtr contextPointer = IntPtr.Zero;
        try
        {
            session.Trace($"SHParseDisplayName starting; path={directoryPath}");
            int parseResult = NativeShell.SHParseDisplayName(directoryPath, IntPtr.Zero, out pidl, 0, out _);
            session.Trace($"SHParseDisplayName finished; hr=0x{parseResult:X8}; pidl=0x{pidl.ToInt64():X}");
            Marshal.ThrowExceptionForHR(parseResult);
            session.ownedPidls.Add(pidl);
            session.Trace("SHBindToObject starting");
            int bindResult = NativeShell.SHBindToObject(IntPtr.Zero, pidl, IntPtr.Zero, NativeShell.ShellFolderId, out folder);
            session.Trace($"SHBindToObject finished; hr=0x{bindResult:X8}");
            Marshal.ThrowExceptionForHR(bindResult);
            session.Trace("CreateViewObject starting");
            int menuResult = folder.CreateViewObject(owner, NativeShell.ContextMenuId, out contextPointer);
            session.Trace($"CreateViewObject finished; hr=0x{menuResult:X8}; context=0x{contextPointer.ToInt64():X}");
            Marshal.ThrowExceptionForHR(menuResult);
            DiagnosticObservers.RecordModules($"context menu {requestId} CreateViewObject");
            session.ownedFolder = folder;
            folder = null;
            session.Initialize(contextPointer, defaultOnly, extendedVerbs);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
        finally
        {
            if (contextPointer != IntPtr.Zero) Marshal.Release(contextPointer);
            if (folder is not null) Marshal.ReleaseComObject(folder);
        }
    }

    private static string? GetParent(string path)
    {
        string normalized = Path.GetFullPath(path);
        string root = Path.GetPathRoot(normalized) ?? string.Empty;
        while (normalized.Length > root.Length &&
            (normalized[normalized.Length - 1] == Path.DirectorySeparatorChar || normalized[normalized.Length - 1] == Path.AltDirectorySeparatorChar))
            normalized = normalized.Substring(0, normalized.Length - 1);
        return Path.GetDirectoryName(normalized);
    }

    private void Initialize(IntPtr contextPointer, bool defaultOnly, bool extendedVerbs)
    {
        if (contextPointer == IntPtr.Zero) throw new InvalidOperationException("Windows 메뉴를 만들 수 없습니다.");
        Trace("Marshal.GetObjectForIUnknown starting");
        contextMenu = (NativeShell.IContextMenu)Marshal.GetObjectForIUnknown(contextPointer);
        Trace("Marshal.GetObjectForIUnknown finished; CreatePopupMenu starting");
        nativeMenu = NativeShell.CreatePopupMenu();
        if (nativeMenu == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        uint flags = extendedVerbs ? NativeShell.ExtendedVerbs : 0;
        if (defaultOnly) flags |= NativeShell.DefaultOnly;
        Trace($"QueryContextMenu starting; menu=0x{nativeMenu.ToInt64():X}; flags=0x{flags:X}");
        int result = contextMenu.QueryContextMenu(nativeMenu, 0, NativeShell.FirstCommand, NativeShell.LastCommand, flags);
        Trace($"QueryContextMenu finished; hr=0x{result:X8}");
        Marshal.ThrowExceptionForHR(result);
        DiagnosticObservers.RecordModules($"context menu {requestId} QueryContextMenu");
    }

    internal IReadOnlyList<ShellMenuEntry> ReadEntries()
    {
        return ReadMenu(nativeMenu, string.Empty, 0);
    }

    private IReadOnlyList<ShellMenuEntry> ReadMenu(IntPtr menu, string parentKey, int depth)
    {
        // Third-party shell extensions can supply arbitrary menus. Bound recursion
        // avoids an extension-created cycle or pathological depth.
        if (depth > 12) return Array.Empty<ShellMenuEntry>();
        var result = new List<ShellMenuEntry>();
        int count = NativeShell.GetMenuItemCount(menu);
        Trace($"ReadMenu starting; depth={depth}; menu=0x{menu.ToInt64():X}; count={count}");
        for (uint index = 0; index < count; index++)
        {
            Trace($"GetMenuItemInfo starting; depth={depth}; index={index}; menu=0x{menu.ToInt64():X}");
            var info = new NativeShell.MenuItemInfo
            {
                Size = (uint)Marshal.SizeOf<NativeShell.MenuItemInfo>(),
                Mask = NativeShell.MenuItemType | NativeShell.MenuItemState | NativeShell.MenuItemId |
                       NativeShell.MenuItemSubmenu | NativeShell.MenuItemString
            };
            if (!NativeShell.GetMenuItemInfo(menu, index, true, ref info))
            {
                Trace($"GetMenuItemInfo failed; depth={depth}; index={index}; error={Marshal.GetLastWin32Error()}");
                continue;
            }
            Trace($"GetMenuItemInfo finished; depth={depth}; index={index}; id={info.Id}; submenu=0x{info.Submenu.ToInt64():X}; textLength={info.TextLength}");
            if ((info.Type & NativeShell.Separator) != 0)
            {
                result.Add(ShellMenuEntry.Separator);
                continue;
            }

            Trace($"ReadLabel starting; depth={depth}; index={index}");
            string label = ReadLabel(menu, index, info.TextLength);
            Trace($"ReadLabel finished; depth={depth}; index={index}; label={label}");
            if (string.IsNullOrWhiteSpace(label)) continue; // owner-drawn items may have no text
            string plainLabel = MenuTranslations.RemoveMnemonics(label);
            if (string.IsNullOrWhiteSpace(plainLabel)) continue; // the label was only a mnemonic
            uint? command = info.Id >= NativeShell.FirstCommand && info.Id <= NativeShell.LastCommand
                ? info.Id - NativeShell.FirstCommand : null;
            string? verb = command is uint commandId ? GetVerb(commandId) : null;
            string key = !string.IsNullOrEmpty(verb)
                ? "verb:" + verb!.ToLowerInvariant()
                : "label:" + parentKey + "/" + plainLabel.ToLowerInvariant();

            IReadOnlyList<ShellMenuEntry> children = Array.Empty<ShellMenuEntry>();
            if (info.Submenu != IntPtr.Zero)
            {
                // Many extensions populate submenus only when the host announces
                // WM_INITMENUPOPUP. The original native HMENU remains alive.
                if (contextMenu is NativeShell.IContextMenu2 extended)
                {
                    Trace($"HandleMenuMsg starting; depth={depth}; index={index}; submenu=0x{info.Submenu.ToInt64():X}");
                    int messageResult = extended.HandleMenuMsg(NativeShell.InitMenuPopup, info.Submenu, (IntPtr)(int)index);
                    Trace($"HandleMenuMsg finished; depth={depth}; index={index}; hr=0x{messageResult:X8}");
                }
                children = ReadMenu(info.Submenu, key, depth + 1);
            }

            result.Add(new ShellMenuEntry(key, MenuTranslations.Translate(plainLabel, verb),
                command, (info.State & NativeShell.Disabled) == 0,
                (info.State & NativeShell.Checked) != 0, children));
        }
        Trace($"ReadMenu finished; depth={depth}; count={result.Count}");
        return result;
    }

    private static string ReadLabel(IntPtr menu, uint index, uint length)
    {
        // A bounded buffer keeps a broken extension from requesting unbounded memory.
        int capacity = (int)Math.Min(length + 1, 32768);
        if (capacity <= 1) return string.Empty;
        IntPtr buffer = Marshal.AllocHGlobal(capacity * sizeof(char));
        try
        {
            var info = new NativeShell.MenuItemInfo
            {
                Size = (uint)Marshal.SizeOf<NativeShell.MenuItemInfo>(),
                Mask = NativeShell.MenuItemString,
                Text = buffer,
                TextLength = (uint)capacity
            };
            return NativeShell.GetMenuItemInfo(menu, index, true, ref info)
                ? Marshal.PtrToStringUni(buffer) ?? string.Empty : string.Empty;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal string? GetVerb(uint command)
    {
        Trace($"GetCommandString starting; command={command}");
        const int maxCharacters = 1024;
        IntPtr buffer = Marshal.AllocHGlobal(maxCharacters * sizeof(char));
        try
        {
            Marshal.WriteInt16(buffer, 0);
            int result = contextMenu!.GetCommandString((UIntPtr)command, NativeShell.UnicodeVerb,
                IntPtr.Zero, buffer, maxCharacters);
            string? verb = result >= 0 ? Marshal.PtrToStringUni(buffer) : null;
            Trace($"GetCommandString finished; command={command}; hr=0x{result:X8}; verb={verb}");
            return verb;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal void Invoke(uint command)
    {
        if (contextMenu is null) return;
        Trace($"Invoke starting; command={command}");
        // ShellExecuteEx resolves the actual file as the properties target.  A
        // context menu created outside Explorer can otherwise resolve properties
        // against the desktop instead of the selected filesystem object.
        if (selection is { Length: 1 } &&
            string.Equals(GetVerb(command), "properties", StringComparison.OrdinalIgnoreCase))
        {
            WindowsProperties.Show(selection[0], owner);
            return;
        }
        var info = new NativeShell.InvokeCommandInfo
        {
            Size = (uint)Marshal.SizeOf<NativeShell.InvokeCommandInfo>(),
            Mask = NativeShell.InvokeUnicode | NativeShell.InvokePoint,
            Window = owner,
            Verb = (IntPtr)command,
            VerbUnicode = (IntPtr)command,
            Show = 1,
            InvocationPoint = new NativeShell.Point { X = point.X, Y = point.Y }
        };
        int result = contextMenu.InvokeCommand(ref info);
        Trace($"InvokeCommand finished; command={command}; hr=0x{result:X8}");
        Marshal.ThrowExceptionForHR(result);
    }

    /// <summary>Shows the native shell menu until it closes or is cancelled.</summary>
    internal void ShowOriginal(Point location, CancellationToken cancellationToken,
        bool? appPasteAvailable = null, Func<uint, bool>? handleCommand = null)
    {
        if (contextMenu is null || nativeMenu == IntPtr.Zero) return;
        if (cancellationToken.IsCancellationRequested) return;
        PrepareOriginalPasteMenu(nativeMenu, ReadEntries(), appPasteAvailable);
        // Some shell extensions draw their own menu items or generate them only
        // as native messages arrive. Keep an escape hatch that lets them do so.
        using var window = new ShellMenuMessageWindow(contextMenu);
        IntPtr handle = window.Handle;
        // The popup runs its own nested message loop, so dismissal has to arrive
        // as a window message handled on this same shell STA.
        using var registration = cancellationToken.Register(
            () => NativeShell.PostMessage(handle, NativeShell.WmCancelMode, IntPtr.Zero, IntPtr.Zero));
        if (cancellationToken.IsCancellationRequested) return;
        const uint returnCommand = 0x0100;
        const uint allowRightButton = 0x0002;
        uint selected;
        try
        {
            // Without foreground ownership the popup can stay visible after the
            // user moves on, so claim it immediately before modelling the menu.
            _ = NativeShell.SetForegroundWindow(handle);
            selected = NativeShell.TrackPopupMenuEx(nativeMenu, returnCommand | allowRightButton,
                location.X, location.Y, handle, IntPtr.Zero);
        }
        finally
        {
            _ = NativeShell.PostMessage(handle, NativeShell.WmNull, IntPtr.Zero, IntPtr.Zero);
        }

        // A cancelled or empty choice is an ordinary dismissal, not a command.
        if (window.IsCancelled || cancellationToken.IsCancellationRequested) return;
        if (selected == AppPasteCommand)
            _ = handleCommand?.Invoke(AppPasteCommand);
        else if (selected >= NativeShell.FirstCommand && selected <= NativeShell.LastCommand)
        {
            uint command = selected - NativeShell.FirstCommand;
            if (handleCommand?.Invoke(command) != true) Invoke(command);
        }
    }

    /// <summary>Hides unavailable native paste items and adds the app action when needed.</summary>
    internal static void PrepareOriginalPasteMenu(IntPtr menu, IEnumerable<ShellMenuEntry> entries, bool? appPasteAvailable)
    {
        List<ShellMenuEntry> pasteEntries = Enumerate(entries).Where(entry => entry.IsPaste).ToList();
        foreach (ShellMenuEntry entry in pasteEntries)
        {
            if (entry.Command is uint command && (!entry.Enabled || appPasteAvailable == false))
                _ = NativeShell.RemoveMenu(menu, command + NativeShell.FirstCommand, 0);
        }
        bool hasEnabledPaste = appPasteAvailable != false && pasteEntries.Any(entry => entry.Enabled);
        if (appPasteAvailable == true && !hasEnabledPaste &&
            !NativeShell.AppendMenu(menu, 0, (UIntPtr)AppPasteCommand, "붙여넣기"))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static IEnumerable<ShellMenuEntry> Enumerate(IEnumerable<ShellMenuEntry> entries)
    {
        foreach (ShellMenuEntry entry in entries)
        {
            yield return entry;
            foreach (ShellMenuEntry child in Enumerate(entry.Children)) yield return child;
        }
    }

    public void Dispose()
    {
        Trace("Dispose starting");
        if (nativeMenu != IntPtr.Zero)
        {
            NativeShell.DestroyMenu(nativeMenu);
            nativeMenu = IntPtr.Zero;
        }
        if (contextMenu is not null)
        {
            Marshal.ReleaseComObject(contextMenu);
            contextMenu = null;
        }
        if (ownedFolder is not null)
        {
            Marshal.ReleaseComObject(ownedFolder);
            ownedFolder = null;
        }
        foreach (IntPtr pidl in ownedPidls) Marshal.FreeCoTaskMem(pidl);
        ownedPidls.Clear();
        Trace("Dispose finished");
    }
}

internal sealed class ShellMenuMessageWindow : NativeWindow, IDisposable
{
    private readonly NativeShell.IContextMenu2? menu2;
    private readonly NativeShell.IContextMenu3? menu3;
    private bool cancelled;

    internal ShellMenuMessageWindow(NativeShell.IContextMenu menu)
    {
        menu2 = menu as NativeShell.IContextMenu2;
        menu3 = menu as NativeShell.IContextMenu3;
        // TrackPopupMenu's message window belongs to this shell STA, not the
        // main application's UI thread. It never appears as a visible window.
        CreateHandle(new CreateParams());
    }

    internal bool IsCancelled => cancelled;

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == NativeShell.WmCancelMode)
        {
            // WM_CANCELMODE arrives on the thread that owns the popup's loop, which
            // is the only thread allowed to end that menu.
            cancelled = true;
            _ = NativeShell.EndMenu();
        }
        if (message.Msg is NativeShell.InitMenuPopup or NativeShell.DrawItem or
            NativeShell.MeasureItem or NativeShell.MenuCharacter)
        {
            if (menu3 is not null && menu3.HandleMenuMsg2((uint)message.Msg,
                message.WParam, message.LParam, out IntPtr result) == 0)
            {
                message.Result = result;
                return;
            }
            if (message.Msg != NativeShell.MenuCharacter && menu2 is not null &&
                menu2.HandleMenuMsg((uint)message.Msg, message.WParam, message.LParam) == 0)
            {
                message.Result = IntPtr.Zero;
                return;
            }
        }
        base.WndProc(ref message);
    }

    public void Dispose() => DestroyHandle();
}

internal sealed record ShellMenuEntry(
    string Key, string Text, uint? Command, bool Enabled, bool Checked,
    IReadOnlyList<ShellMenuEntry> Children, bool IsSeparator = false)
{
    internal bool IsPaste
    {
        get
        {
            if (Key.Equals("verb:paste", StringComparison.OrdinalIgnoreCase)) return true;
            if (!Key.StartsWith("label:", StringComparison.OrdinalIgnoreCase)) return false;
            int separator = Key.LastIndexOf('/');
            if (separator < 0) return false;
            string label = Key.Substring(separator + 1).Trim();
            return label.Equals("paste", StringComparison.OrdinalIgnoreCase) ||
                label.Equals("붙여넣기", StringComparison.OrdinalIgnoreCase);
        }
    }
    internal static readonly ShellMenuEntry Separator = new("", "", null, false, false,
        Array.Empty<ShellMenuEntry>(), true);
}
