using NKExplorer.Configuration;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

/// <summary>Settings model, normalization, recent-history persistence and image-budget checks.</summary>
internal static class PreferencesTests
{
    internal static Task TestPreferencesAndHistory(string sandbox)
    {
        string directory = Path.Combine(sandbox, "preferences");
        Directory.CreateDirectory(directory);

        // A file written before these properties existed must load every new default.
        string settingsPath = Path.Combine(directory, "settings.json");
        File.WriteAllText(settingsPath, "{\"LastLocation\":\"C:\\\\old\"}");
        UserSettings defaults = new SettingsStore(directory).Load();
        Check(defaults.LastLocation == @"C:\old", "An existing setting was lost while loading defaults.");
        Check(!defaults.AlwaysRunAsAdministrator && !defaults.EnableDebugLogging && defaults.EnableLongPaths && !defaults.SingleClickOpen &&
            !defaults.SingleClickDoubleClickProperties && !defaults.DoubleClickBackgroundUp,
            "New general preference defaults changed.");
        Check(defaults.PreviewCacheSizeMB == 256 && defaults.HighlightRecentFolders && !defaults.SaveRecentOnExit &&
            defaults.RecentLimit == 20, "New recent/cache preference defaults changed.");
        Check(defaults.FontFamilyName is null && defaults.FontSize == 13 && !defaults.BoldFont,
            "New font preference defaults changed.");
        Check(defaults.ListItemSpacing == 2 && defaults.TileItemSpacing == 8 && defaults.SidebarItemSpacing == 0 &&
            defaults.TabSpacing == 2, "New spacing defaults changed.");
        Check(defaults.TileSize == 124, "The default tile size changed.");
        Check(defaults.TabBackground is null && defaults.SidebarBackground is null &&
            defaults.ExplorerBackground is null && defaults.NavigationBackground is null &&
            defaults.StatusBackground is null, "Area backgrounds must default to the system theme.");
        Check(defaults.TabLayouts.Count == 0, "A fresh tab layout list was not empty.");

        // Bounds are clamped, colors validated, and null collections recovered.
        var store = new SettingsStore(directory);
        store.Save(new UserSettings { SingleClickOpen = true, SingleClickDoubleClickProperties = true, EnableDebugLogging = true });
        UserSettings clickSettings = store.Load();
        Check(clickSettings.SingleClickOpen && clickSettings.SingleClickDoubleClickProperties && clickSettings.EnableDebugLogging,
            "The general preferences did not survive a settings round-trip.");
        store.Save(new UserSettings
        {
            PreviewCacheSizeMB = 1,
            RecentLimit = 2,
            FontSize = 200,
            ListItemSpacing = -5,
            TileItemSpacing = 99,
            TileSize = 500,
            SidebarItemSpacing = -1,
            TabSpacing = 50,
            FontFamilyName = "   ",
            TabBackground = "#abcdef",
            SidebarBackground = "red",
            ExplorerBackground = "#12345",
            NavigationBackground = "#GGGGGG",
            StatusBackground = "#012345",
            RecentFolderBackground = "#abcdef",
            FavoriteFolders = null!,
            ContextMenuFavoriteIds = null!,
            OpenTabs = null!,
            TabLayouts =
            [
                new TabLayoutSettings { Paths = ["C:\\a", "", "C:\\b", "C:\\c", "C:\\d", "C:\\e"], ActivePaneIndex = 2 },
                new TabLayoutSettings { Paths = [" ", null!], ActivePaneIndex = 9 },
                null!
            ]
        });
        UserSettings clamped = new SettingsStore(directory).Load();
        Check(clamped.PreviewCacheSizeMB == 32 && clamped.RecentLimit == 5 && clamped.FontSize == 24,
            "Minimum/maximum bounds were not applied to cache, recent and font size.");
        Check(clamped.ListItemSpacing == 0 && clamped.TileItemSpacing == 24 && clamped.SidebarItemSpacing == 0 &&
            clamped.TabSpacing == 24, "Spacing bounds were not applied.");
        Check(clamped.TileSize == 244, "Tile size was not clamped.");
        Check(clamped.FontFamilyName is null, "A blank font name was not normalized to the system default.");
        Check(clamped.TabBackground == "#ABCDEF" && clamped.SidebarBackground is null &&
            clamped.ExplorerBackground is null && clamped.NavigationBackground is null &&
            clamped.StatusBackground == "#012345" && clamped.RecentFolderBackground == "#ABCDEF",
            "Color validation did not keep only opaque #RRGGBB values.");
        Check(clamped.FavoriteFolders.Count == 0 && clamped.ContextMenuFavoriteIds.Count == 0 &&
            clamped.OpenTabs.Count == 0, "Null collections were not recovered.");
        Check(clamped.TabLayouts.Count == 1 && clamped.TabLayouts[0].Paths.SequenceEqual(new[] { "C:\\a", "C:\\b", "C:\\c" }) &&
            clamped.TabLayouts[0].ActivePaneIndex == 1,
            "Split layouts were not limited to three paths with a mapped active pane.");

        // An old four-pane layout keeps the active fourth path as the new rightmost pane.
        store.Save(new UserSettings
        {
            TabLayouts =
            [
                new TabLayoutSettings { Paths = ["C:\\a", "C:\\b", "C:\\c", "C:\\d"], ActivePaneIndex = 3 }
            ]
        });
        clamped = new SettingsStore(directory).Load();
        Check(clamped.TabLayouts.Count == 1 &&
            clamped.TabLayouts[0].Paths.SequenceEqual(new[] { "C:\\a", "C:\\b", "C:\\d" }) &&
            clamped.TabLayouts[0].ActivePaneIndex == 2,
            "A four-pane layout with the fourth pane active did not keep the first two and the active pane.");
        store.Save(new UserSettings { RecentFolderBackground = "blue" });
        Check(new SettingsStore(directory).Load().RecentFolderBackground is null,
            "An invalid recent-folder color was not reset to the theme default.");
        store.Save(new UserSettings { RecentFolderBackground = "#123456" });
        Check(new SettingsStore(directory).Load().RecentFolderBackground == "#123456",
            "A recent-folder color did not round-trip through settings.json.");
        Check(Path.Combine(directory, "recent.json") == new SettingsStore(directory).RecentFilePath,
            "The recent file is not stored beside settings.json.");

        store.Save(new UserSettings { PreviewCacheSizeMB = 5000, RecentLimit = 500, FontSize = 1,
            ListItemSpacing = 100, TileItemSpacing = 100, SidebarItemSpacing = 100, TabSpacing = 100 });
        clamped = new SettingsStore(directory).Load();
        Check(clamped.PreviewCacheSizeMB == 2048 && clamped.RecentLimit == 50 && clamped.FontSize == 10 &&
            clamped.ListItemSpacing == 24 && clamped.TileItemSpacing == 24 && clamped.SidebarItemSpacing == 24 &&
            clamped.TabSpacing == 24, "Upper/lower bounds were not applied.");
        store.Save(new UserSettings { RecentLimit = 5, PreviewCacheSizeMB = 2048 });
        clamped = new SettingsStore(directory).Load();
        Check(clamped.RecentLimit == 5 && clamped.PreviewCacheSizeMB == 2048, "Boundary values were not preserved.");

        // Recent history lives in its own file; settings saves never rewrite it and vice versa.
        store.SaveRecent(new[] { "C:\\recent\\a", "c:\\recent\\B", "C:\\recent\\a", " ", @"\\server\share\f" });
        store.Save(new UserSettings { LastLocation = @"C:\changed" });
        IReadOnlyList<string> recent = new SettingsStore(directory).LoadRecent();
        Check(recent.Count == 3 && recent[0] == @"C:\recent\a" && recent[1].EndsWith("recent\\B", StringComparison.OrdinalIgnoreCase) &&
            recent[2] == @"\\server\share\f", "Recent history order or duplicate suppression changed.");
        Check(File.Exists(Path.Combine(directory, "recent.json")) &&
            !File.ReadAllText(settingsPath).Contains("C:\\\\recent\\\\a", StringComparison.OrdinalIgnoreCase) &&
            !File.ReadAllText(Path.Combine(directory, "recent.json")).Contains("changed", StringComparison.OrdinalIgnoreCase),
            "Recent history leaked into settings.json or settings leaked into recent.json.");
        store.SaveRecent([]);
        Check(new SettingsStore(directory).LoadRecent().Count == 0, "An empty recent list was not persisted to clear history.");
        File.WriteAllText(Path.Combine(directory, "recent.json"), "{broken");
        Check(new SettingsStore(directory).LoadRecent().Count == 0, "Corrupt recent history did not recover to an empty list.");
        Check(!Directory.EnumerateFiles(directory, ".recent-*.tmp").Any(), "A temporary recent file was left behind.");

        // A failed settings write after a successful recent write must not move the recent location.
        string root = Path.Combine(sandbox, "preferences-fallback");
        string blocked = Path.Combine(root, "blocked");
        string usable = Path.Combine(root, "usable");
        Directory.CreateDirectory(root);
        File.WriteAllText(blocked, "not a directory");
        Directory.CreateDirectory(usable);
        SettingsStore split = SettingsStore.CreateForDirectories([blocked, usable]);
        split.SaveRecent(new[] { "C:\\recent" });
        Check(string.Equals(split.RecentFilePath, Path.Combine(usable, "recent.json"), StringComparison.OrdinalIgnoreCase),
            "Recent history did not fall back to the usable candidate.");
        // After recent history succeeds in the usable candidate, make settings.json
        // impossible to write in every candidate and verify the recent location survives.
        Directory.CreateDirectory(Path.Combine(usable, "settings.json"));
        bool failed = false;
        try { split.Save(new UserSettings()); } catch (IOException) { failed = true; }
        Check(failed, "A settings failure was hidden.");
        Check(File.Exists(Path.Combine(usable, "recent.json")) &&
            string.Equals(split.RecentFilePath, Path.Combine(usable, "recent.json"), StringComparison.OrdinalIgnoreCase),
            "A failed settings write changed the successful recent-history location.");

        // Recent-directory list semantics: adjustable limit, restore order, membership.
        var recentList = new RecentDirectories();
        Check(recentList.Limit == 20, "The default recent limit changed.");
        for (int index = 0; index < 30; index++) recentList.Record(Path.Combine(sandbox, $"item-{index:D2}"));
        Check(recentList.Items.Count == 20 && recentList.Items[0] == Path.Combine(sandbox, "item-29") &&
            recentList.Contains(Path.Combine(sandbox, "item-10")) && !recentList.Contains(Path.Combine(sandbox, "item-09")),
            "Default recent limit or membership failed.");
        recentList.SetLimit(5);
        Check(recentList.Items.Count == 5 && recentList.Items[^1] == Path.Combine(sandbox, "item-25") &&
            !recentList.Contains(Path.Combine(sandbox, "item-24")), "Shrinking the recent limit did not drop the oldest entries.");
        recentList.SetLimit(999);
        Check(recentList.Limit == 50, "The recent limit was not capped at 50.");
        recentList.SetLimit(1);
        Check(recentList.Limit == 5, "The recent limit was not floored at 5.");
        string[] saved = { Path.Combine(sandbox, "a"), Path.Combine(sandbox, "b"), Path.Combine(sandbox, "c"),
            Path.Combine(sandbox, "d"), Path.Combine(sandbox, "e"), Path.Combine(sandbox, "f") };
        recentList.Restore(saved);
        Check(recentList.Items.SequenceEqual(saved.Take(5)) && recentList.Limit == 5,
            "Restoring recent history changed its order or ignored the configured limit.");
        string? rootPath = Path.GetPathRoot(sandbox);
        if (rootPath is not null)
        {
            recentList.Record(rootPath);
            Check(recentList.Items[0] == ExplorerTab.NormalizePath(rootPath), "A drive root lost its separator when recorded.");
        }
        return Task.CompletedTask;
    }

    internal static Task TestBitmapStoreBudget(string sandbox)
    {
        var store = new PreviewBitmapStore(32);
        long megabyte = 1024 * 1024;
        Check(store.BudgetBytes == 32 * megabyte, "The initial byte budget is wrong.");
        // Fill the budget with 4 MB entries; the oldest must be evicted first.
        for (int index = 0; index < 8; index++) store.AddEntry($"image-{index}", 4 * megabyte);
        Check(store.Count == 8 && store.UsedBytes == 32 * megabyte, "The store did not fill its budget exactly.");
        store.AddEntry("image-8", 4 * megabyte);
        Check(store.Count == 8 && store.UsedBytes == 32 * megabyte && !store.TryGet("image-0", out _) &&
            store.TryGet("image-1", out _), "Adding an image did not evict only the oldest entry.");
        // Touch image-1 so image-2 becomes the least recently used.
        Check(store.TryGet("image-1", out _), "A retained image could not be read.");
        store.AddEntry("image-9", 4 * megabyte);
        Check(!store.TryGet("image-2", out _) && store.TryGet("image-1", out _), "Eviction did not respect recent use.");
        store.AddEntry("tiny", 1);
        Check(store.TryGet("tiny", out _), "A small entry could not be stored.");
        store.AddEntry("oversized", 64 * megabyte);
        Check(!store.TryGet("oversized", out _) && store.UsedBytes <= store.BudgetBytes,
            "An entry larger than the budget was retained or broke accounting.");
        // Shrinking from 64 MB to the 32 MB floor evicts the oldest entries immediately.
        var shrinking = new PreviewBitmapStore(64);
        for (int index = 0; index < 16; index++) shrinking.AddEntry($"big-{index}", 4 * megabyte);
        Check(shrinking.Count == 16 && shrinking.UsedBytes == 64 * megabyte, "The 64 MB store did not fill its budget.");
        shrinking.SetBudget(32);
        Check(shrinking.Count == 8 && shrinking.UsedBytes == 32 * megabyte && !shrinking.TryGet("big-0", out _) &&
            shrinking.TryGet("big-15", out _), "Shrinking the budget did not evict older entries immediately.");
        shrinking.SetBudget(1);
        Check(shrinking.BudgetBytes == 32 * megabyte, "The budget was not clamped to the 32 MB floor.");
        shrinking.Dispose();
        store.Clear();
        Check(store.Count == 0 && store.UsedBytes == 0, "Clearing the store left entries or byte accounting behind.");
        store.Dispose();
        store.AddEntry("after-dispose", 1);
        Check(store.Count == 0, "A disposed store accepted a new entry.");

        // Independent caches own separate stores while a shared cache keeps the shared one across Reset.
        var shared = new PreviewBitmapStore(64);
        using (var first = new PreviewImageCache(1, shared))
        using (var second = new PreviewImageCache(1, shared))
        {
            Check(ReferenceEquals(first.Store, shared) && ReferenceEquals(second.Store, shared),
                "A shared bitmap store was not reused by the views.");
            shared.AddEntry("shared-image", 1024);
            first.Reset();
            Check(shared.TryGet("shared-image", out _), "Resetting a view cleared the shared bitmap store.");
        }
        Check(shared.TryGet("shared-image", out _), "Disposing a view's cache disposed the shared store.");
        shared.Dispose();
        return Task.CompletedTask;
    }
}
