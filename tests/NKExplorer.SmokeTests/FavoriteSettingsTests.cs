using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NKExplorer.Configuration;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;
using Button = Avalonia.Controls.Button;
using ListBox = Avalonia.Controls.ListBox;
using TabControl = Avalonia.Controls.TabControl;

namespace NKExplorer.SmokeTests;

internal static class FavoriteSettingsTests
{
    internal static void Run(string sandbox)
    {
        string directory = Path.Combine(sandbox, "favorite-settings");
        var store = new SettingsStore(directory);
        var source = new UserSettings
        {
            FavoriteFolders = [@"C:\one", @"C:\two", @"C:\three"],
            ContextMenuFavoriteIds = new HashSet<string>(["verb:properties", "verb:open", "label:/7-zip", "verb:paste", "verb:rename", "label:/삭제 취소"], StringComparer.OrdinalIgnoreCase),
            ContextMenuFavoriteOrder = ["verb:open", "VERB:OPEN", "verb:properties", "verb:paste", "stale"],
            ContextMenuFavoriteLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["label:/7-zip"] = "7-Zip",
                ["stale"] = "Stale"
            }
        };
        store.Save(source);
        source = store.Load();
        Check(source.ContextMenuFavoriteOrder.SequenceEqual(new[] { "verb:open", "verb:properties" }),
            "Favorite order did not discard duplicate or stale IDs.");
        Check(!source.ContextMenuFavoriteLabels.ContainsKey("stale"), "Stale command labels were retained.");
        Check(!source.ContextMenuFavoriteIds.Contains("verb:paste") && !source.ContextMenuFavoriteIds.Contains("verb:rename") &&
            !source.ContextMenuFavoriteIds.Contains("label:/삭제 취소"), "A built-in command was treated as a removable favorite.");

        var dialog = new SettingsWindow(source) { ShowInTaskbar = false };
        try
        {
            dialog.Show();
            dialog.FindControl<TabControl>("Tabs")!.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            var folders = dialog.FindControl<ListBox>("FavoriteFolderList")!;
            var commands = dialog.FindControl<ListBox>("ContextFavoriteList")!;
            Check(folders.Items.Count == 3 && commands.Items.Count == 3,
                "Settings did not show saved folders and command favorites.");

            folders.SelectedIndex = 2;
            Click(dialog, "FolderUpButton");
            folders.SelectedIndex = 2;
            Click(dialog, "FolderRemoveButton");
            commands.SelectedIndex = 2;
            Click(dialog, "ContextUpButton");
            commands.SelectedIndex = 0;
            Click(dialog, "ContextRemoveButton");

            UserSettings result = dialog.BuildResult();
            Check(result.FavoriteFolders.SequenceEqual(new[] { @"C:\one", @"C:\three" }),
                "Folder favorite changes were not reflected in the confirmed order.");
            Check(result.ContextMenuFavoriteOrder.SequenceEqual(new[] { "label:/7-zip", "verb:properties" }) &&
                result.ContextMenuFavoriteIds.SetEquals(new[] { "label:/7-zip", "verb:properties" }) &&
                result.ContextMenuFavoriteLabels["label:/7-zip"] == "7-Zip",
                "Command favorite order, removal, or display labels were lost.");
            Check(source.FavoriteFolders.Count == 3 && source.ContextMenuFavoriteIds.Contains("verb:open"),
                "Editing the dialog changed live settings before confirmation.");

            Click(dialog, "DefaultsButton");
            Check(dialog.BuildResult().FavoriteFolders.SequenceEqual(result.FavoriteFolders) &&
                dialog.BuildResult().ContextMenuFavoriteOrder.SequenceEqual(result.ContextMenuFavoriteOrder),
                "Restoring preference defaults unexpectedly discarded favorite edits.");

            store.Save(result);
            UserSettings reloaded = store.Load();
            Check(reloaded.FavoriteFolders.SequenceEqual(result.FavoriteFolders) &&
                reloaded.ContextMenuFavoriteOrder.SequenceEqual(result.ContextMenuFavoriteOrder) &&
                reloaded.ContextMenuFavoriteLabels["LABEL:/7-ZIP"] == "7-Zip",
                "Favorite changes did not survive reopening settings.");
        }
        finally { dialog.Close(); }
    }

    private static void Click(SettingsWindow dialog, string buttonName)
    {
        dialog.FindControl<Button>(buttonName)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
}
