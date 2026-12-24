using Avalonia.Controls;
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
    }
}
