using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using NKExplorer.Configuration;
using NKExplorer.Core;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;
using Button = Avalonia.Controls.Button;
using ToolTip = Avalonia.Controls.ToolTip;

namespace NKExplorer.SmokeTests;

/// <summary>Retained index snapshots, nested-root freshness, exclusion lifetimes and stale button UI.</summary>
internal static class IndexRetentionTests
{
    internal static async Task TestNestedRootsAndLifetimes(string sandbox)
    {
        DirectoryIndexCache.WatcherDisabledForTests = true;
        try
        {
            await RunNestedRootsAndLifetimes(sandbox);
        }
        finally
        {
            DirectoryIndexCache.WatcherDisabledForTests = false;
        }
    }

    private static async Task RunNestedRootsAndLifetimes(string sandbox)
    {
        string root = Path.Combine(sandbox, "index-retention");
        string a = Path.Combine(root, "A"), b = Path.Combine(a, "B"), c = Path.Combine(root, "C");
        Directory.CreateDirectory(b);
        Directory.CreateDirectory(c);
        File.WriteAllBytes(Path.Combine(a, "a.txt"), [1]);
        File.WriteAllBytes(Path.Combine(b, "b.txt"), [2, 2]);
        File.WriteAllBytes(Path.Combine(c, "c.txt"), [3, 3, 3]);
        await Task.Delay(300);
        var service = new DirectoryIndexService();
        var cache = new DirectoryIndexCache(action => action(),
            async (path, progress, token) => await service.BuildAsync(path, progress, token));
        int snapshotsPublished = 0;
        cache.SnapshotsChanged += () => snapshotsPublished++;
        try
        {
            await IndexAsync(cache, a);
            await IndexAsync(cache, b);
            Check(cache.FindFor(a)?.Root == a && cache.FindFor(b)?.Root == b,
                "The deepest cached root was not selected for a nested folder.");
            DirectoryIndexSnapshot snapshotA = cache.FindFor(a)!, snapshotB = cache.FindFor(b)!;
            int publishedBeforeStale = snapshotsPublished;

            // A changed path marks every containing cached root stale, but no snapshot is dropped.
            cache.MarkPathsChanged([Path.Combine(b, "b.txt")]);
            Check(cache.IsStaleFor(a) && cache.IsStaleFor(b) && !cache.IsStaleFor(c) &&
                ReferenceEquals(cache.FindFor(a), snapshotA) && ReferenceEquals(cache.FindFor(b), snapshotB) &&
                cache.GetFolderSize(a) == 3 && cache.GetFolderSize(b) == 2,
                "Marking a nested change lost snapshots/totals or failed to mark every containing root.");
            Check(snapshotsPublished == publishedBeforeStale,
                "Marking roots stale published or removed snapshots.");

            // Exclusions are per root generation, distinguish files/folders, and feed immutable lookups.
            Check(cache.ExcludeIndexPath(Path.Combine(b, "b.txt"), false),
                "Excluding an indexed file did not change the cache.");
            DirectoryIndexCache.FolderSizeLookup fileLookup = cache.CaptureFolderSizeLookup(b);
            Check(fileLookup.CurrentExclusions.Count == 1 &&
                DirectoryIndexCache.IsExcluded(Path.Combine(b, "b.txt"), fileLookup.CurrentExclusions) &&
                !DirectoryIndexCache.IsExcluded(Path.Combine(b, "other.txt"), fileLookup.CurrentExclusions),
                "A file exclusion was not exact or was not included in the captured lookup.");
            Check(cache.ExcludeIndexPath(b, true), "Excluding an indexed folder did not change the cache.");
            DirectoryIndexCache.FolderSizeLookup folderLookup = cache.CaptureFolderSizeLookup(b);
            Check(DirectoryIndexCache.IsExcluded(Path.Combine(b, "nested", "x.txt"), folderLookup.CurrentExclusions) &&
                DirectoryIndexCache.IsExcluded(b, folderLookup.CurrentExclusions) &&
                !DirectoryIndexCache.IsExcluded(c, folderLookup.CurrentExclusions),
                "A folder exclusion did not hide its descendant paths.");

            // A successful re-index of the nested root clears only its own stale state and exclusions.
            DirectoryIndexSnapshot oldB = cache.FindFor(b)!;
            await IndexAsync(cache, b);
            Check(!cache.IsStaleFor(b) && cache.IsStaleFor(a) && cache.FindFor(b)?.Root == b &&
                !ReferenceEquals(cache.FindFor(b), oldB),
                "Re-indexing the nested root cleared the outer stale state or failed to replace its own snapshot.");
            Check(cache.CaptureFolderSizeLookup(b).CurrentExclusions.Count == 0,
                "A successfully replaced root kept exclusions from its previous generation.");
            DirectoryIndexCache.FolderSizeLookup outerLookup = cache.CaptureFolderSizeLookup(a);
            Check(outerLookup.Current?.Root == a && outerLookup.CurrentExclusions.Count == 2 &&
                DirectoryIndexCache.IsExcluded(b, outerLookup.CurrentExclusions),
                "The outer root's own generation lost or mixed its exclusions after the nested root was re-indexed.");

            // Capture the stale outer entry, replace it, then deliver a delayed old-generation event.
            (object oldEntry, int oldGeneration) = FindEntry(cache, a);
            await IndexAsync(cache, a);
            Check(!cache.IsStaleFor(a) && !cache.IsStaleFor(b) && !cache.IsStaleFor(c),
                "Re-indexing the outer root did not clear stale state for nested and independent roots.");
            Check(cache.CaptureFolderSizeLookup(a).CurrentExclusions.Count == 0,
                "The outer root kept exclusions from its previous generation after a successful re-index.");
            MethodInfo markStale = typeof(DirectoryIndexCache).GetMethod("MarkStale",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            markStale.Invoke(cache, [oldEntry, oldGeneration]);
            Check(!cache.IsStaleFor(a) && cache.FindFor(a) is not null,
                "A delayed watcher event from the previous generation contaminated the new snapshot.");
        }
        finally
        {
            cache.Dispose();
        }

        // MRU eviction discards a generation's exclusions; rebuilding that root starts clean.
        var evictionCache = new DirectoryIndexCache(action => action(),
            async (path, progress, token) => await service.BuildAsync(path, progress, token));
        try
        {
            string[] folders = new string[4];
            for (int index = 0; index < folders.Length; index++)
            {
                folders[index] = Path.Combine(root, $"MRU-{index}");
                Directory.CreateDirectory(folders[index]);
               File.WriteAllBytes(Path.Combine(folders[index], "file.txt"), new byte[index + 1]);
           }
            await Task.Delay(300);
            foreach (string folder in folders.Take(3)) await IndexAsync(evictionCache, folder);
            Check(evictionCache.ExcludeIndexPath(Path.Combine(folders[1], "file.txt"), false),
                "The eviction fixture could not be excluded.");
            Check(evictionCache.FindForUse(folders[0]) is not null &&
                evictionCache.FindForUse(folders[0]) is not null,
                "Promoting the first root for eviction failed.");
            await IndexAsync(evictionCache, folders[3]);
            Check(evictionCache.FindFor(folders[1]) is null,
                "The least recently used root was not evicted.");
            await IndexAsync(evictionCache, folders[1]);
            Check(evictionCache.CaptureFolderSizeLookup(folders[1]).CurrentExclusions.Count == 0,
                "Exclusions survived MRU eviction and re-indexing.");
        }
        finally
        {
            evictionCache.Dispose();
        }

        // State queries use the deepest containing root; a point-in-time refresh must not
        // mark an independently indexed child that has its own watcher.
        string pointRoot = Path.Combine(root, "Point");
        string pointChild = Path.Combine(pointRoot, "Child");
        Directory.CreateDirectory(pointChild);
        File.WriteAllBytes(Path.Combine(pointRoot, "root.txt"), [4]);
        File.WriteAllBytes(Path.Combine(pointChild, "child.txt"), [5]);
        DirectoryIndexCache.WatcherDisabledForTests = true;
        DirectoryIndexCache? pointCache = null;
        try
        {
            pointCache = new DirectoryIndexCache(action => action(),
                async (path, progress, token) => await service.BuildAsync(path, progress, token));
            await IndexAsync(pointCache, pointRoot);
            Check(pointCache.IsPointInTime(pointRoot), "An unwatched root was not point-in-time.");
            DirectoryIndexCache.WatcherDisabledForTests = false;
            try
            {
                await Task.Delay(400);
                await IndexAsync(pointCache, pointChild);
                DirectoryIndexSnapshot retained = pointCache.FindFor(pointRoot)!;
                pointCache.MarkPointInTimeStale(Path.Combine(pointChild, "child.txt"));
                Check(!pointCache.IsStaleFor(pointRoot) && !pointCache.IsStaleFor(pointChild) &&
                    !pointCache.IsPointInTime(pointChild),
                    "A point-in-time stale marker was applied to a deeper watched child instead of the deepest root rule.");
                pointCache.MarkPointInTimeStale(Path.Combine(pointRoot, "root.txt"));
                Check(pointCache.IsPointInTime(pointRoot) && pointCache.IsStaleFor(pointRoot) &&
                    ReferenceEquals(pointCache.FindFor(pointRoot), retained) && pointCache.GetFolderSize(pointChild) == 1 &&
                    !pointCache.IsStaleFor(pointChild),
                    "A point-in-time refresh dropped its snapshot or marked the independent child.");
            }
            finally
            {
                DirectoryIndexCache.WatcherDisabledForTests = true;
            }
        }
        finally
        {
            pointCache?.Dispose();
        }
    }

    internal static async Task TestMainWindowSplitStaleButton(string sandbox)
    {
        DirectoryIndexCache.WatcherDisabledForTests = true;
        try
        {
            await RunMainWindowSplitStaleButton(sandbox);
        }
        finally
        {
            DirectoryIndexCache.WatcherDisabledForTests = false;
        }
    }

    private static async Task RunMainWindowSplitStaleButton(string sandbox)
    {
        string root = Path.Combine(sandbox, "index-button-split");
        string dirA = Path.Combine(root, "A"), dirB = Path.Combine(root, "B");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        File.WriteAllBytes(Path.Combine(dirA, "a.txt"), [1]);
        File.WriteAllBytes(Path.Combine(dirB, "b.txt"), [2]);
        string storeDirectory = Path.Combine(root, "settings");
        Directory.CreateDirectory(storeDirectory);
        var store = new SettingsStore(storeDirectory);
        store.Save(new UserSettings { LastLocation = dirA });
        MainWindow? window = null;
        try
        {
            window = new MainWindow(null, store, null, Path.Combine(root, "transfers"));
            window.Show();
            await WaitUiAsync(() => window.ActiveTab?.CurrentPath == dirA, "The split index window did not open.");
            await window.SetSplitCountAsync(2);
            await WaitUiAsync(() => window.ActiveWorkspace is { Panes.Count: 2 } workspace &&
                workspace.Panes[1].CurrentPath == dirA, "The split index panes did not load.");
            ExplorerWorkspace split = window.ActiveWorkspace!;
            ExplorerTab left = split.Panes[0], right = split.Panes[1];
            await right.NavigateAsync(dirB);
            await WaitUiAsync(() => right.CurrentPath == dirB, "The right split pane did not navigate.");
            split.Select(1);
            Dispatcher.UIThread.RunJobs();

            var cacheField = typeof(MainWindow).GetField("indexCache", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var cache = (DirectoryIndexCache)cacheField.GetValue(window)!;
            await Task.Delay(300);
            await IndexAsync(cache, dirA);
            await IndexAsync(cache, dirB);
            Button indexButton = window.FindControl<Button>("IndexButton")!;

            cache.MarkPathsChanged([Path.Combine(dirA, "a.txt")]);
            Dispatcher.UIThread.RunJobs();
            Check(!indexButton.Classes.Contains("stale"),
                "The active right pane inherited the other pane's stale index button.");
            split.Select(0);
            Dispatcher.UIThread.RunJobs();
            Check(indexButton.Classes.Contains("stale"),
                "Switching to the split pane with the changed index did not add the stale class.");
            Check(ToolTip.GetTip(indexButton) is string staleTip &&
                staleTip.Contains("기존 인덱스로 검색 중", StringComparison.Ordinal),
                "The stale index button did not explain that the existing index remains searchable.");
            split.Select(1);
            Dispatcher.UIThread.RunJobs();
            Check(!indexButton.Classes.Contains("stale"),
                "Switching back to the fresh split pane left the stale styling on the index button.");

            cache.Toggle(dirA, left);
            Check(await WaitAsync(() => !cache.IsRunning && !cache.IsStaleFor(dirA) &&
                cache.FindFor(dirA)?.Root == dirA, TimeSpan.FromSeconds(20)),
                "The split pane's stale index was not rebuilt.");
            split.Select(0);
            Dispatcher.UIThread.RunJobs();
            Check(!indexButton.Classes.Contains("stale"),
                "A successful re-index did not clear the red index button.");
        }
        finally
        {
            try { window?.Close(); } catch (Exception) { }
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task IndexAsync(DirectoryIndexCache cache, string root)
    {
        cache.Toggle(root, null);
        bool ready = await WaitAsync(() => !cache.IsRunning && cache.FindFor(root)?.Root == root &&
            !cache.IsStaleFor(root), TimeSpan.FromSeconds(20));
        Check(ready, $"The index for {root} was not published fresh: running={cache.IsRunning}, " +
            $"stale={cache.IsStaleFor(root)}, root={cache.FindFor(root)?.Root}, result={cache.LastResult}");
    }

    private static (object Entry, int Generation) FindEntry(DirectoryIndexCache cache, string root)
    {
        var rootsField = typeof(DirectoryIndexCache).GetField("roots", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (object entry in (System.Collections.IEnumerable)rootsField.GetValue(cache)!)
        {
            object snapshot = entry.GetType().GetProperty("Snapshot", BindingFlags.Instance |
                BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(entry)!;
            string snapshotRoot = (string)snapshot.GetType().GetProperty("Root")!.GetValue(snapshot)!;
            if (!string.Equals(snapshotRoot, root, StringComparison.OrdinalIgnoreCase)) continue;
            int generation = (int)entry.GetType().GetProperty("Generation", BindingFlags.Instance |
                BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(entry)!;
            return (entry, generation);
        }
        throw new InvalidOperationException("The cached root entry was not found for " + root);
    }

    private static async Task<bool> WaitAsync(Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (condition()) return true;
            await Task.Delay(15);
        }
        return condition();
    }

    private static async Task WaitUiAsync(Func<bool> condition, string message)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(20) && !condition())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
        Check(condition(), message);
    }
}
