using Avalonia.Controls;
using NKExplorer.Configuration;
using NKExplorer.Shell;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;
using MenuItem = Avalonia.Controls.MenuItem;

namespace NKExplorer.SmokeTests;

internal static class ShellMenuBehaviorTests
{
    internal static void Run()
    {
        var favorites = new HashSet<string>(["verb:open", "verb:properties", "verb:paste"], StringComparer.OrdinalIgnoreCase);
        var order = new List<string> { "VERB:PROPERTIES", "verb:open" };
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int saves = 0;
        var builder = new ShellContextMenu.ShellMenuBuilder(favorites, () => saves++, _ => { }, () => { },
            favoriteOrder: order, favoriteLabels: labels);
        ShellMenuEntry Leaf(string key, string text, uint command) => new(key, text, command, true, false, []);
        List<MenuItem> root = builder.Build([
            Leaf("verb:open", "열기", 1), Leaf("verb:paste", "붙여넣기", 2),
            Leaf("verb:properties", "속성", 3), Leaf("verb:rename", "이름 변경", 4),
            Leaf("verb:print", "인쇄", 5)
        ]);

        Check(root.Count == 4 && root[0].Header is "속성" && root[1].Header is "열기" &&
            root[2].Header is "더 보기" && root[3].Header is "Windows 원본 메뉴",
            "Saved shell favorites were not shown in the configured order or a built-in appeared as a favorite.");
        var more = root[2].Items.OfType<ShellContextMenu.FavoriteMenuItem>().ToArray();
        Check(more[1] is { HasStar: false } && more[3] is { HasStar: false },
            "Built-in paste or rename exposed a removable favorite star.");
        builder.ToggleFavorite("verb:rename");
        Check(saves == 0 && !favorites.Contains("verb:rename"), "A built-in command was added as a favorite.");

        builder.ToggleFavorite("verb:print");
        Check(saves == 1 && order[^1] == "verb:print" && labels["verb:print"] == "인쇄",
            "Starring a shell command did not store its order and readable label.");
        builder.ToggleFavorite("verb:properties");
        Check(saves == 2 && !order.Contains("VERB:PROPERTIES", StringComparer.OrdinalIgnoreCase) &&
            !labels.ContainsKey("verb:properties"),
            "Removing a shell favorite left its order or label behind.");

        int calls = 0;
        var host = new MenuItem();
        ShellContextMenu.FillLoaded(host.Items,
        [
            new ShellContextAppCommand("삭제 취소", () => calls++, IsEnabled: false),
            new ShellContextAppCommand("삭제", () => calls++, Visible: false)
        ], []);
        Check(host.Items.Count == 2 && host.Items[0] is MenuItem { Header: "삭제 취소", IsEnabled: false } &&
            host.Items[1] is Separator && calls == 0,
            "Unavailable or hidden app commands were not presented correctly.");

        // These commands disappear completely, including their separator, when
        // they cannot run. They are still retained for native shell routing.
        ShellContextAppCommand[] unavailable =
        [
            ShellContextAppCommand.WhenAvailable("붙여넣기", () => calls++, false, "paste"),
            ShellContextAppCommand.WhenAvailable("삭제 취소", () => calls++, false),
            ShellContextAppCommand.WhenAvailable("이름 바꾸기 취소", () => calls++, false)
        ];
        ShellContextMenu.FillLoading(host.Items, unavailable);
        Check(host.Items.Count == 1 && host.Items[0] is MenuItem { Header: "메뉴 불러오는 중…" } &&
            unavailable[0] is { ShellVerb: "paste", IsEnabled: false, Visible: false },
            "Unavailable commands or a dangling separator appeared while loading.");
        ShellContextMenu.FillLoaded(host.Items, unavailable, [new MenuItem { Header = "Windows 원본 메뉴" }]);
        Check(host.Items.Count == 1 && host.Items[0] is MenuItem { Header: "Windows 원본 메뉴" },
            "Unavailable commands or a dangling separator appeared after loading.");
        ShellContextMenu.FillError(host.Items, unavailable, new InvalidOperationException(), _ => { });
        Check(host.Items.Count == 1 && host.Items[0] is MenuItem,
            "Unavailable commands or a dangling separator appeared after a shell error.");

        ShellContextAppCommand[] available =
        [
            ShellContextAppCommand.WhenAvailable("붙여넣기", () => calls++, true, "paste"),
            ShellContextAppCommand.WhenAvailable("삭제 취소", () => calls += 10, true),
            ShellContextAppCommand.WhenAvailable("이름 바꾸기 취소", () => calls += 100, true)
        ];
        ShellContextMenu.FillLoaded(host.Items, available, [new MenuItem { Header = "Windows 원본 메뉴" }]);
        Check(host.Items.Count == 5 && host.Items[3] is Separator &&
            host.Items.Take(3).OfType<MenuItem>().All(item => item.IsEnabled),
            "Available commands did not appear at the top of the menu.");
        foreach (MenuItem item in host.Items.Take(3).OfType<MenuItem>())
            item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Check(calls == 111, "An available paste or undo command did not invoke its action.");

        List<MenuItem> orderedShellItems = builder.Build([Leaf("verb:print", "인쇄", 5)]);
        int archiveClicks = 0;
        var archiveHost = new MenuItem();
        ShellContextMenu.FillLoaded(archiveHost.Items,
            [new ShellContextAppCommand(ContextMenuFavorites.ArchiveCheckLabel, () => archiveClicks++,
                Tag: ContextMenuFavorites.ArchiveCheckId)],
            orderedShellItems, null);
        MenuItem archiveItem = archiveHost.Items.OfType<MenuItem>().First();
        Check(archiveItem.Header is string header && header == ContextMenuFavorites.ArchiveCheckLabel &&
            archiveItem.Tag is "app:check-archives" && archiveHost.Items[1] is Separator &&
            archiveHost.Items.OfType<MenuItem>().Any(item => item.Tag is "app:more") &&
            archiveHost.Items.OfType<MenuItem>().Last().Tag is "app:original",
            "The archive check command did not use the existing app menu presentation and gateway order.");
        archiveItem.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Check(archiveClicks == 1, "The archive check menu command did not invoke its action exactly once.");

        int folderClicks = 0;
        var verifyHost = new MenuItem();
        ShellContextAppCommand verification = ShellContextAppCommand.Submenu(ContextMenuFavorites.VerifyLabel,
        [
            new ShellContextAppCommand(ContextMenuFavorites.VerifyFolderLabel, () => folderClicks++,
                Tag: ContextMenuFavorites.VerifyFolderId),
            new ShellContextAppCommand(ContextMenuFavorites.ArchiveCheckLabel, () => archiveClicks++,
                Tag: ContextMenuFavorites.ArchiveCheckId)
        ], ContextMenuFavorites.VerifyId);
        ShellContextMenu.FillLoaded(verifyHost.Items, [verification], orderedShellItems, null);
        MenuItem verifyItem = verifyHost.Items.OfType<MenuItem>().First();
        Check(verifyItem.Header is ContextMenuFavorites.VerifyLabel && verifyItem.Tag is ContextMenuFavorites.VerifyId &&
            verifyItem.Items.Count == 2 && verifyItem.Items.OfType<Separator>().Count() == 0 &&
            verifyItem.Items[0] is MenuItem { Header: ContextMenuFavorites.VerifyFolderLabel,
                Tag: ContextMenuFavorites.VerifyFolderId } &&
            verifyItem.Items[1] is MenuItem { Header: ContextMenuFavorites.ArchiveCheckLabel,
                Tag: ContextMenuFavorites.ArchiveCheckId } &&
            verifyHost.Items[1] is Separator,
            "The verification submenu did not present its two child commands in order without an inner separator.");
        var verifyFolderChild = (MenuItem)verifyItem.Items[0]!;
        var verifyArchiveChild = (MenuItem)verifyItem.Items[1]!;
        verifyFolderChild.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        verifyArchiveChild.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Check(folderClicks == 1 && archiveClicks == 2,
            "A verification submenu command did not invoke its own action exactly once.");
        ShellContextMenu.FillLoaded(host.Items, available, orderedShellItems,
            ["app:original", "verb:print", "app:paste", "app:undo-delete", "app:more", "app:undo-rename"]);
        Check(host.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).SequenceEqual(
            new[] { "Windows 원본 메뉴", "인쇄", "붙여넣기", "삭제 취소", "더 보기", "이름 바꾸기 취소" }),
            "Built-ins and shell favorites did not follow their shared configured order.");

        var noPasteBuilder = new ShellContextMenu.ShellMenuBuilder(new HashSet<string>(), () => { }, _ => { }, () => { },
            appPasteAvailable: false);
        List<MenuItem> noPaste = noPasteBuilder.Build([
            Leaf("verb:open", "열기", 1), ShellMenuEntry.Separator,
            Leaf("verb:paste", "붙여넣기", 2), Leaf("label:/붙여넣기", "붙여넣기", 3),
            Leaf("verb:print", "인쇄", 4),
            new ShellMenuEntry("label:/edit", "편집", null, true, false,
                [Leaf("label:label:/edit/paste", "붙여넣기", 5), Leaf("verb:copy", "복사", 6)])]);
        MenuItem filteredMore = noPaste.Single(item => item.Header is "더 보기");
        Check(filteredMore.Items.OfType<MenuItem>().All(item => item.Header is not "붙여넣기") &&
            filteredMore.Items.OfType<Separator>().Count() == 1,
            "An unavailable native paste command or a dangling separator remained in '더 보기'.");
        MenuItem editSubmenu = filteredMore.Items.OfType<MenuItem>().Single(item => item.Header is "편집");
        Check(editSubmenu.Items.Count == 1 && editSubmenu.Items[0] is MenuItem { Header: "복사" },
            "An unavailable nested paste without a shell verb remained in '더 보기'.");

        var pasteBuilder = new ShellContextMenu.ShellMenuBuilder(new HashSet<string>(), () => { }, _ => { }, () => { },
            appPasteAvailable: true);
        List<MenuItem> pasteItems = pasteBuilder.Build([
            new ShellMenuEntry("verb:paste", "붙여넣기", 1, false, false, []),
            Leaf("verb:paste", "붙여넣기", 2)]);
        MenuItem availableMore = pasteItems.Single(item => item.Header is "더 보기");
        Check(availableMore.Items.OfType<MenuItem>().Count(item => item.Header is "붙여넣기") == 1,
            "The shell menu did not distinguish available and unavailable paste entries.");

        CheckNativePasteVisibility();
    }

    private static void CheckNativePasteVisibility()
    {
        static uint IdAt(IntPtr menu, uint position)
        {
            var info = new NativeShell.MenuItemInfo
            {
                Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeShell.MenuItemInfo>(),
                Mask = NativeShell.MenuItemId
            };
            Check(NativeShell.GetMenuItemInfo(menu, position, true, ref info), "Could not inspect the native menu.");
            return info.Id;
        }

        foreach ((bool? available, bool shellEnabled, uint? expected) in new (bool?, bool, uint?)[]
        {
            (false, true, null),
            (false, false, null),
            (true, false, ShellMenuSession.AppPasteCommand),
            (true, true, NativeShell.FirstCommand + 1),
            (null, false, null),
            (null, true, NativeShell.FirstCommand + 1)
        })
        {
            IntPtr menu = NativeShell.CreatePopupMenu();
            Check(menu != IntPtr.Zero, "Could not create a native test menu.");
            try
            {
                Check(NativeShell.AppendMenu(menu, shellEnabled ? 0u : 1u,
                    (UIntPtr)(NativeShell.FirstCommand + 1), "붙여넣기"), "Could not add native paste.");
                ShellMenuSession.PrepareOriginalPasteMenu(menu,
                    [new ShellMenuEntry("verb:paste", "붙여넣기", 1, shellEnabled, false, [])], available);
                int count = NativeShell.GetMenuItemCount(menu);
                Check(expected is null ? count == 0 : count == 1 && IdAt(menu, 0) == expected.Value,
                    "The native menu showed the wrong paste availability or action.");
            }
            finally { NativeShell.DestroyMenu(menu); }
        }

        foreach ((bool available, bool shellEnabled) in new[] { (false, true), (false, false), (true, true), (true, false) })
        {
            IntPtr menu = NativeShell.CreatePopupMenu();
            IntPtr submenu = NativeShell.CreatePopupMenu();
            Check(menu != IntPtr.Zero && submenu != IntPtr.Zero, "Could not create nested native test menus.");
            bool attached = false;
            try
            {
                Check(NativeShell.AppendMenu(submenu, shellEnabled ? 0u : 1u,
                    (UIntPtr)(NativeShell.FirstCommand + 1), "붙여넣기"), "Could not add nested native paste.");
                attached = NativeShell.AppendMenu(menu, 0x10, (UIntPtr)(nuint)submenu, "편집");
                Check(attached, "Could not attach the native submenu.");
                var nested = new ShellMenuEntry("label:/edit", "편집", null, true, false,
                    [new ShellMenuEntry("label:label:/edit/paste", "붙여넣기", 1, shellEnabled, false, [])]);
                ShellMenuSession.PrepareOriginalPasteMenu(menu, [nested], available);
                Check(NativeShell.GetMenuItemCount(submenu) == (available && shellEnabled ? 1 : 0),
                    "The native submenu showed an unavailable paste entry.");
                int expectedRootCount = available && !shellEnabled ? 2 : 1;
                Check(NativeShell.GetMenuItemCount(menu) == expectedRootCount &&
                    (expectedRootCount == 1 || IdAt(menu, 1) == ShellMenuSession.AppPasteCommand),
                    "The original menu lost or duplicated the available app paste action.");
            }
            finally
            {
                NativeShell.DestroyMenu(menu);
                if (!attached) NativeShell.DestroyMenu(submenu);
            }
        }
    }
}
