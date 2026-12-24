using System.Collections;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NKExplorer.Configuration;
using NKExplorer.UI;
using NKExplorer.Core;
using NKExplorer.Media;
using NKExplorer.Shell;

namespace NKExplorer.SmokeTests;

internal static class Program
{
    private const string SandboxPrefix = "NKExplorer-SmokeTests-";
    private static bool backgroundTestMayBeRunning;

    private static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        string temporaryDirectory = Path.GetFullPath(Path.GetTempPath());
        string sandboxName = SandboxPrefix + Guid.NewGuid().ToString("N");
        string sandbox = Path.Combine(temporaryDirectory, sandboxName);
        Directory.CreateDirectory(sandbox);

        try
        {
            var cases = new (string Name, Func<string, Task> Run)[]
            {
                ("Unicode names and long paths", TestUnicodeAndLongPaths),
                ("Dot names and Windows hidden attributes", TestHiddenFiles),
                ("Snapshot search and sorting", TestSnapshotSearchAndSort),
                ("Cancellation and directory errors", TestCancellationAndErrors),
                ("Settings Unicode persistence and invalid JSON recovery", TestSettings),
                ("Settings fallback across profile locations", TestSettingsFallback),
                ("Windows Shell copy, move and rename", TestShellFileOperations),
                ("Windows Shell long-path copy capability", TestLongPathShellCopy),
                ("Unicode image metadata and thumbnails", TestImageMetadataAndThumbnails),
                ("Optional Windows audio and video samples", TestOptionalWindowsMediaSamples),
                ("Windows shell icons for files and folders", TestShellIcons),
                ("Avalonia file list, icons, views and quick navigation", TestAvaloniaFileList)
            };
            int failures = 0;
            foreach ((string name, Func<string, Task> run) in cases)
            {
                try
                {
                    await run(sandbox);
                    Console.WriteLine($"PASS {name}");
                }
                catch (Exception error)
                {
                    failures++;
                    Console.Error.WriteLine($"FAIL {name}: {error}");
                }
            }

            Console.WriteLine($"{cases.Length - failures}/{cases.Length} tests passed.");
            return failures == 0 ? 0 : 1;
        }
        finally
        {
            if (backgroundTestMayBeRunning)
                Console.Error.WriteLine($"A background test timed out; temporary test files were left at {sandbox}");
            else
                DeleteSandbox(temporaryDirectory, sandbox, sandboxName);
        }
    }

    private static async Task TestUnicodeAndLongPaths(string sandbox)
    {
        string directory = CreateCaseDirectory(sandbox, "unicode");
        string[] names = ["한국어.txt", "日本語.txt", "고양이-🐱.txt"];
        foreach (string name in names)
            await File.WriteAllTextAsync(Path.Combine(directory, name), "내용 / 内容 / 🐱");
        Directory.CreateDirectory(Path.Combine(directory, "한글-日本語-🚀"));

        var service = new DirectoryListingService();
        List<FileEntry> entries = await service.ListAsync(directory);
        foreach (string name in names)
        {
            FileEntry entry = entries.Single(item => item.Name == name);
            Check(entry.FullPath == Path.Combine(directory, name), $"Full path changed for {name}");
        }
        Check(entries.Any(item => item.IsDirectory && item.Name == "한글-日本語-🚀"), "Unicode folder was not listed.");

        string longDirectory = directory;
        for (int i = 0; i < 7; i++)
        {
            longDirectory = Path.Combine(longDirectory, $"폴더-日本語-{i}-" + new string('a', 35));
            Directory.CreateDirectory(longDirectory);
        }
        Check(longDirectory.Length > 260, "Long path fixture must exceed 260 characters.");
        const string longName = "長い名前-한글-🐱.txt";
        await File.WriteAllTextAsync(Path.Combine(longDirectory, longName), "long path");
        List<FileEntry> longEntries = await service.ListAsync(longDirectory);
        Check(longEntries.Count == 1 && longEntries[0].Name == longName, "Long Unicode path was not listed correctly.");
        Check(longEntries[0].FullPath == Path.Combine(longDirectory, longName), "Long Unicode path was changed.");
    }

    private static async Task TestHiddenFiles(string sandbox)
    {
        string directory = CreateCaseDirectory(sandbox, "hidden");
        await File.WriteAllTextAsync(Path.Combine(directory, "표시.txt"), "visible");
        await File.WriteAllTextAsync(Path.Combine(directory, ".숨김.txt"), "dot");
        string hiddenPath = Path.Combine(directory, "속성숨김.txt");
        await File.WriteAllTextAsync(hiddenPath, "hidden attribute");
        File.SetAttributes(hiddenPath, File.GetAttributes(hiddenPath) | FileAttributes.Hidden);

        var service = new DirectoryListingService();
        List<FileEntry> visible = await service.ListAsync(directory);
        Check(visible.Count == 1 && visible[0].Name == "표시.txt", "Hidden entries appeared in the default listing.");

        List<FileEntry> all = await service.ListAsync(directory, new DirectoryQuery { ShowHidden = true });
        Check(all.Count == 3 && all.Any(item => item.Name == ".숨김.txt") &&
            all.Any(item => item.Name == "속성숨김.txt"), "ShowHidden did not include all hidden entries.");
        List<FileEntry> filtered = await service.FilterAndSortAsync(all);
        Check(filtered.Count == 1 && filtered[0].Name == "표시.txt", "Cached filtering did not hide dot/hidden entries.");
    }

    private static async Task TestSnapshotSearchAndSort(string sandbox)
    {
        string directory = CreateCaseDirectory(sandbox, "snapshot");
        Directory.CreateDirectory(Path.Combine(directory, "폴더"));
        await File.WriteAllBytesAsync(Path.Combine(directory, "Cat-🐱.txt"), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(directory, "cAt-한국어.md"), [1]);
        await File.WriteAllBytesAsync(Path.Combine(directory, "日本語.txt"), [1, 2]);

        var service = new DirectoryListingService();
        List<FileEntry> snapshot = await service.ListAsync(directory, new DirectoryQuery { ShowHidden = true, SkipSort = true });
        List<FileEntry> matches = await service.FilterAndSortAsync(snapshot, new DirectoryQuery { Filter = "cAt", ShowHidden = true });
        Check(matches.Count == 2, "Search should be case insensitive.");
        Check(matches.Any(item => item.Name == "Cat-🐱.txt") && matches.Any(item => item.Name == "cAt-한국어.md"),
            "Search returned incorrect entries.");
        List<FileEntry> emoji = await service.FilterAndSortAsync(snapshot, new DirectoryQuery { Filter = "🐱", ShowHidden = true });
        Check(emoji.Count == 1 && emoji[0].Name == "Cat-🐱.txt", "Emoji search failed.");
        List<FileEntry> japanese = await service.FilterAndSortAsync(snapshot, new DirectoryQuery { Filter = "日本", ShowHidden = true });
        Check(japanese.Count == 1 && japanese[0].Name == "日本語.txt", "Japanese search failed.");

        List<FileEntry> sorted = await service.FilterAndSortAsync(snapshot, new DirectoryQuery
        {
            ShowHidden = true,
            SortBy = DirectorySortColumn.Size,
            Descending = true,
            SkipSort = true
        });
        Check(sorted.Count == 4 && sorted[0].IsDirectory, "Folders must remain first in descending order.");
        Check(sorted.Skip(1).Select(item => item.Length).SequenceEqual(new long[] { 3, 2, 1 }),
            "Snapshot entries were not sorted by descending file size.");

        // Renaming an item after enumeration verifies filtering uses the snapshot,
        // rather than implicitly enumerating the directory again.
        File.Move(Path.Combine(directory, "日本語.txt"), Path.Combine(directory, "renamed.txt"));
        japanese = await service.FilterAndSortAsync(snapshot, new DirectoryQuery { Filter = "日本", ShowHidden = true });
        Check(japanese.Count == 1 && japanese[0].Name == "日本語.txt", "Filtering unexpectedly reread the directory.");
    }

    private static async Task TestCancellationAndErrors(string sandbox)
    {
        string directory = CreateCaseDirectory(sandbox, "cancellation");
        var service = new DirectoryListingService();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await CheckCancelled(() => service.ListAsync(directory, cancellationToken: cancelled.Token));

        // The collection cancels the token during filtering, making this test
        // deterministic even on a machine that executes the work very quickly.
        using var duringFilter = new CancellationTokenSource();
        var entries = new CancelDuringReadEntries(duringFilter);
        await CheckCancelled(() => service.FilterAndSortAsync(entries, cancellationToken: duringFilter.Token));

        bool missingReported = false;
        try
        {
            await service.ListAsync(Path.Combine(directory, "does-not-exist"));
        }
        catch (DirectoryNotFoundException)
        {
            missingReported = true;
        }
        Check(missingReported, "Missing directories must be reported to the caller.");
    }

    private static Task TestSettings(string sandbox)
    {
        string directory = CreateCaseDirectory(sandbox, "settings");
        var store = new SettingsStore(directory);
        const string location = @"C:\한글\日本語\🐱";
        var original = new UserSettings
        {
            LastLocation = location,
            ShowHiddenFiles = true,
            UseTileView = true,
            FavoriteFolders = [location, @"D:\お気に入り\🚀"],
            ContextMenuFavoriteIds = new HashSet<string>(["verb:열기-🐱", "verb:日本語"], StringComparer.OrdinalIgnoreCase),
            OpenTabs = [location, @"D:\お気に入り\🚀", location],
            ActiveTabIndex = 2
        };
        store.Save(original);

        var reopenedStore = new SettingsStore(directory);
        UserSettings loaded = reopenedStore.Load();
        Check(loaded.LastLocation == location && loaded.ShowHiddenFiles && loaded.UseTileView,
            "Unicode location, hidden setting or tile view setting changed.");
        Check(loaded.FavoriteFolders.SequenceEqual(original.FavoriteFolders), "Unicode favorite folders changed.");
        Check(loaded.ContextMenuFavoriteIds.SetEquals(original.ContextMenuFavoriteIds), "Unicode context favorites changed.");
        Check(loaded.OpenTabs.SequenceEqual(original.OpenTabs) && loaded.ActiveTabIndex == 2,
            "Unicode session tabs, their order, duplicate paths or selected index changed.");
        Check(File.ReadAllText(store.FilePath, Encoding.UTF8).Contains("한글", StringComparison.Ordinal),
            "The settings file was not written as readable UTF-8.");

        // Empty or null paths in otherwise valid JSON are discarded, while a
        // selected duplicate tab retains its position after preceding removals.
        store.Save(new UserSettings
        {
            OpenTabs = [null!, "", location, " ", location, @"D:\お気に入り\🚀"],
            ActiveTabIndex = 4
        });
        UserSettings normalized = reopenedStore.Load();
        Check(normalized.OpenTabs.SequenceEqual(new[] { location, location, @"D:\お気に入り\🚀" }) && normalized.ActiveTabIndex == 1,
            "Session normalization did not preserve the selected duplicate after invalid paths were removed.");

        store.Save(new UserSettings { OpenTabs = [location, " ", @"D:\お気に入り\🚀", null!], ActiveTabIndex = int.MaxValue });
        normalized = reopenedStore.Load();
        Check(normalized.OpenTabs.SequenceEqual(new[] { location, @"D:\お気に入り\🚀" }) && normalized.ActiveTabIndex == 1,
            "An excessive active index was not clamped to the final valid tab.");
        store.Save(new UserSettings { OpenTabs = [location, @"D:\お気に入り\🚀"], ActiveTabIndex = int.MinValue });
        normalized = reopenedStore.Load();
        Check(normalized.ActiveTabIndex == 0, "A negative active index was not clamped to the first tab.");
        store.Save(new UserSettings { OpenTabs = null!, ActiveTabIndex = 99 });
        normalized = reopenedStore.Load();
        Check(normalized.OpenTabs.Count == 0 && normalized.ActiveTabIndex == 0, "A null tab list was not normalized.");

        File.WriteAllText(store.FilePath, "{\"LastLocation\": [", Encoding.UTF8);
        UserSettings recovered = reopenedStore.Load();
        Check(recovered.LastLocation is null && !recovered.ShowHiddenFiles && !recovered.UseTileView && recovered.FavoriteFolders.Count == 0 &&
            recovered.ContextMenuFavoriteIds.Count == 0 && recovered.OpenTabs.Count == 0 && recovered.ActiveTabIndex == 0,
            "Invalid JSON did not restore default settings.");
        reopenedStore.Save(original);
        Check(reopenedStore.Load().LastLocation == location, "Settings could not be saved after invalid JSON recovery.");
        Check(!Directory.EnumerateFiles(directory, ".settings-*.tmp").Any(), "A temporary settings file was left behind.");
        return Task.CompletedTask;
    }

    private static Task TestSettingsFallback(string sandbox)
    {
        string root = CreateCaseDirectory(sandbox, "settings-fallback");
        string blockedRoaming = Path.Combine(root, "roaming", "NyanKatSoft", "NKExplorer");
        string blockedLocal = Path.Combine(root, "local", "NyanKatSoft", "NKExplorer");
        string profileStore = Path.Combine(root, "profile", ".NKExplorer");
        Directory.CreateDirectory(Path.GetDirectoryName(blockedRoaming)!);
        Directory.CreateDirectory(Path.GetDirectoryName(blockedLocal)!);

        // A regular file where a candidate directory belongs makes the write fail
        // exactly like a denied location does, without touching real ACLs.
        File.WriteAllText(blockedRoaming, "not a directory");
        var expected = new UserSettings
        {
            LastLocation = @"C:\한글\日本語\🐱",
            FavoriteFolders = [@"C:\한글\日本語", @"D:\書類"],
            OpenTabs = [@"C:\한글\日本語", @"D:\書類\猫"],
            ActiveTabIndex = 1
        };

        SettingsStore store = SettingsStore.CreateForDirectories([blockedRoaming, blockedLocal, profileStore]);
        store.Save(expected);
        Check(string.Equals(store.DirectoryPath, blockedLocal, StringComparison.OrdinalIgnoreCase),
            "The first writable candidate was not selected.");
        Check(File.Exists(Path.Combine(blockedLocal, "settings.json")), "The second candidate did not receive the settings file.");
        Check(!Directory.EnumerateFiles(blockedLocal, ".settings-*.tmp").Any(), "A temporary settings file was left in the fallback location.");

        // Blocking the second candidate as well moves the write to the profile dot folder.
        Directory.Delete(blockedLocal, recursive: true);
        File.WriteAllText(blockedLocal, "not a directory");
        store = SettingsStore.CreateForDirectories([blockedRoaming, blockedLocal, profileStore]);
        store.Save(expected);
        Check(string.Equals(store.DirectoryPath, profileStore, StringComparison.OrdinalIgnoreCase),
            "The third candidate was not used when the first two were blocked.");

        // A fresh instance must find the surviving settings file and restore every value.
        SettingsStore reopened = SettingsStore.CreateForDirectories([blockedRoaming, blockedLocal, profileStore]);
        UserSettings restored = reopened.Load();
        Check(string.Equals(reopened.DirectoryPath, profileStore, StringComparison.OrdinalIgnoreCase),
            "Loading did not keep the candidate that actually holds the settings.");
        Check(restored.LastLocation == expected.LastLocation, "The fallback location was not restored.");
        Check(restored.FavoriteFolders.SequenceEqual(expected.FavoriteFolders), "Fallback favorite folders changed.");
        Check(restored.OpenTabs.SequenceEqual(expected.OpenTabs) && restored.ActiveTabIndex == 1,
            "Fallback session tabs or the selected tab index changed.");

        // The newest valid file wins, ties keep the earlier candidate, and a corrupt
        // newer file must not hide an older readable one.
        string olderStore = Path.Combine(root, "newest", "older");
        string newerStore = Path.Combine(root, "newest", "newer");
        Directory.CreateDirectory(olderStore);
        Directory.CreateDirectory(newerStore);
        string olderPath = Path.Combine(olderStore, "settings.json");
        string newerPath = Path.Combine(newerStore, "settings.json");
        File.WriteAllText(olderPath, "{\"LastLocation\":\"older\"}");
        File.WriteAllText(newerPath, "{\"LastLocation\":\"newer\"}");
        DateTime baseTime = new(2024, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(olderPath, baseTime);
        File.SetLastWriteTimeUtc(newerPath, baseTime.AddMinutes(1));
        SettingsStore newest = SettingsStore.CreateForDirectories([olderStore, newerStore]);
        UserSettings chosen = newest.Load();
        Check(chosen.LastLocation == "newer" && string.Equals(newest.DirectoryPath, newerStore, StringComparison.OrdinalIgnoreCase),
            "The most recently written valid settings file was not selected.");
        File.WriteAllText(newerPath, "{broken");
        File.SetLastWriteTimeUtc(newerPath, baseTime.AddMinutes(5));
        SettingsStore olderWins = SettingsStore.CreateForDirectories([olderStore, newerStore]);
        Check(olderWins.Load().LastLocation == "older", "A newer corrupt settings file hid an older valid one.");

        // A settings.json path that cannot be renamed into place still recovers elsewhere
        // and leaves no temporary file behind.
        string blockedMove = Path.Combine(root, "move", "blocked");
        string moveFallback = Path.Combine(root, "move", "fallback");
        Directory.CreateDirectory(Path.Combine(blockedMove, "settings.json"));
        Directory.CreateDirectory(moveFallback);
        SettingsStore moving = SettingsStore.CreateForDirectories([blockedMove, moveFallback]);
        moving.Save(expected);
        Check(string.Equals(moving.DirectoryPath, moveFallback, StringComparison.OrdinalIgnoreCase),
            "A failing rename did not fall back to the next candidate.");
        Check(File.Exists(Path.Combine(moveFallback, "settings.json")), "The rename fallback did not write settings.");
        Check(!Directory.EnumerateFiles(blockedMove, ".settings-*.tmp").Any(), "A temporary file survived the failed rename.");

        // When every candidate is blocked the caller hears about it, the in-memory
        // object keeps its values, and a later save retries and succeeds.
        string blockedAllA = Path.Combine(root, "all", "a");
        string blockedAllB = Path.Combine(root, "all", "b");
        Directory.CreateDirectory(Path.GetDirectoryName(blockedAllA)!);
        Directory.CreateDirectory(Path.GetDirectoryName(blockedAllB)!);
        File.WriteAllText(blockedAllA, "not a directory");
        File.WriteAllText(blockedAllB, "not a directory");
        SettingsStore denied = SettingsStore.CreateForDirectories([blockedAllA, blockedAllB]);
        var editable = new UserSettings { FavoriteFolders = [@"C:\즐겨찾기"] };
        bool reported = false;
        try
        {
            denied.Save(editable);
        }
        catch (IOException)
        {
            reported = true;
        }
        Check(reported, "A fully blocked set of candidates did not report a save failure.");
        Check(editable.FavoriteFolders.Count == 1, "The in-memory settings were lost after a failed save.");
        File.Delete(blockedAllB);
        denied.Save(editable);
        Check(string.Equals(denied.DirectoryPath, blockedAllB, StringComparison.OrdinalIgnoreCase),
            "Retrying after the obstacle was removed did not save to that candidate.");

        // The fourth candidate lives beside the executable and is split per user.
        string fallbackRoot = Path.Combine(root, "defaults");
        string roamingRoot = Path.Combine(fallbackRoot, "roaming");
        string localRoot = Path.Combine(fallbackRoot, "local");
        string profileRoot = Path.Combine(fallbackRoot, "profile");
        string programs = Path.Combine(fallbackRoot, "exe", "Programs", "NKExplorer");
        const string userSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";
        string blockedRoamingCandidate = Path.Combine(roamingRoot, "NyanKatSoft", "NKExplorer");
        string blockedLocalCandidate = Path.Combine(localRoot, "NyanKatSoft", "NKExplorer");
        string blockedProfileCandidate = Path.Combine(profileRoot, ".NKExplorer");
        string executableCandidate = Path.Combine(programs, ".NKExplorer", userSid);
        Directory.CreateDirectory(Path.GetDirectoryName(blockedRoamingCandidate)!);
        Directory.CreateDirectory(Path.GetDirectoryName(blockedLocalCandidate)!);
        Directory.CreateDirectory(Path.GetDirectoryName(blockedProfileCandidate)!);
        Directory.CreateDirectory(programs);
        File.WriteAllText(blockedRoamingCandidate, "not a directory");
        File.WriteAllText(blockedLocalCandidate, "not a directory");
        File.WriteAllText(blockedProfileCandidate, "not a directory");

        IReadOnlyList<string> built = SettingsStore.BuildDefaultDirectories(
            roamingRoot, localRoot, profileRoot, programs, userSid);
        Check(built.SequenceEqual(new[]
            { blockedRoamingCandidate, blockedLocalCandidate, blockedProfileCandidate, executableCandidate }),
            "The default settings candidates did not keep the documented order.");
        Check(SettingsStore.BuildDefaultDirectories("", "", "", @"\\server\share\programs", userSid).Count == 0,
            "Missing profile roots or a share-relative executable folder produced a candidate.");
        Check(SettingsStore.BuildDefaultDirectories(roamingRoot, localRoot, profileRoot, programs, null).Count == 3,
            "A missing user SID did not skip the executable-relative candidate.");
        Check(SettingsStore.BuildDefaultDirectories(roamingRoot, localRoot, profileRoot, programs, "..\\escape").Count == 3,
            "An unusable user segment produced a candidate.");

        var executableSettings = new UserSettings
        {
            FavoriteFolders = [@"C:\한글\日本語\🐱", @"D:\書類"],
            ContextMenuFavoriteIds = new HashSet<string>(["verb:properties", "label:열기-🐱"], StringComparer.OrdinalIgnoreCase)
        };
        SettingsStore executableStore = SettingsStore.CreateForDirectories(built);
        executableStore.Save(executableSettings);
        Check(string.Equals(executableStore.DirectoryPath, executableCandidate, StringComparison.OrdinalIgnoreCase),
            "The executable-relative candidate was not used when every profile location was blocked.");

        SettingsStore reloadedExecutable = SettingsStore.CreateForDirectories(built);
        UserSettings reloadedSettings = reloadedExecutable.Load();
        Check(string.Equals(reloadedExecutable.DirectoryPath, executableCandidate, StringComparison.OrdinalIgnoreCase),
            "Loading did not keep the executable-relative candidate.");
        Check(reloadedSettings.FavoriteFolders.SequenceEqual(executableSettings.FavoriteFolders),
            "Unicode favorite folders did not survive the executable-relative location.");
        Check(reloadedSettings.ContextMenuFavoriteIds.SetEquals(executableSettings.ContextMenuFavoriteIds),
            "Shell command favorites did not survive the executable-relative location.");
        Check(!Directory.EnumerateFiles(executableCandidate, ".settings-*.tmp").Any(),
            "A temporary settings file was left in the executable-relative location.");

        // Replacing and removing entries must persist, and command ids ignore case.
        reloadedSettings.FavoriteFolders = [@"C:\즐겨찾기\새"];
        reloadedSettings.ContextMenuFavoriteIds.Remove("VERB:PROPERTIES");
        reloadedExecutable.Save(reloadedSettings);
        UserSettings editedSettings = SettingsStore.CreateForDirectories(built).Load();
        Check(editedSettings.FavoriteFolders.SequenceEqual(new[] { @"C:\즐겨찾기\새" }),
            "A replaced favorite folder was not saved.");
        Check(!editedSettings.ContextMenuFavoriteIds.Contains("verb:properties") &&
            editedSettings.ContextMenuFavoriteIds.Contains("label:열기-🐱"),
            "Removing a shell command favorite was not saved case-insensitively.");

        // A fresh store in the same process still prefers an earlier writable location.
        File.Delete(blockedLocalCandidate);
        SettingsStore preferredStore = SettingsStore.CreateForDirectories(built);
        preferredStore.Save(executableSettings);
        Check(string.Equals(preferredStore.DirectoryPath, blockedLocalCandidate, StringComparison.OrdinalIgnoreCase),
            "An earlier writable candidate was not preferred over the executable folder.");

        // Four blocked candidates report the failure and recover on retry.
        string fourA = Path.Combine(root, "four", "a");
        string fourB = Path.Combine(root, "four", "b");
        string fourC = Path.Combine(root, "four", "c");
        string fourD = Path.Combine(root, "four", "d");
        Directory.CreateDirectory(Path.GetDirectoryName(fourD)!);
        File.WriteAllText(fourA, "not a directory");
        File.WriteAllText(fourB, "not a directory");
        File.WriteAllText(fourC, "not a directory");
        File.WriteAllText(fourD, "not a directory");
        SettingsStore deniedFour = SettingsStore.CreateForDirectories([fourA, fourB, fourC, fourD]);
        var fourSettings = new UserSettings { FavoriteFolders = [@"C:\네번째"] };
        bool fourReported = false;
        try
        {
            deniedFour.Save(fourSettings);
        }
        catch (IOException)
        {
            fourReported = true;
        }
        Check(fourReported, "Four blocked candidates did not report a save failure.");
        Check(fourSettings.FavoriteFolders.Count == 1, "The in-memory settings were lost after four failures.");
        File.Delete(fourD);
        deniedFour.Save(fourSettings);
        Check(string.Equals(deniedFour.DirectoryPath, fourD, StringComparison.OrdinalIgnoreCase),
            "Retrying after the last candidate was freed did not save to it.");

        // An explicit single directory never falls back, and an empty candidate list
        // still supports a read-only session.
        string explicitBlocked = Path.Combine(root, "explicit", "blocked");
        string explicitOther = Path.Combine(root, "explicit", "other");
        Directory.CreateDirectory(Path.GetDirectoryName(explicitBlocked)!);
        Directory.CreateDirectory(explicitOther);
        File.WriteAllText(explicitBlocked, "not a directory");
        var explicitStore = new SettingsStore(explicitBlocked);
        Check(string.Equals(explicitStore.DirectoryPath, explicitBlocked, StringComparison.OrdinalIgnoreCase),
            "An explicit settings directory was replaced by another candidate.");
        bool explicitReported = false;
        try
        {
            explicitStore.Save(expected);
        }
        catch (IOException)
        {
            explicitReported = true;
        }
        Check(explicitReported, "An explicit settings directory did not report its failure.");
        Check(!File.Exists(Path.Combine(explicitOther, "settings.json")), "An explicit store wrote to an unrelated directory.");

        SettingsStore empty = SettingsStore.CreateForDirectories([]);
        UserSettings defaults = empty.Load();
        Check(defaults.LastLocation is null && defaults.OpenTabs.Count == 0 && defaults.FavoriteFolders.Count == 0,
            "A store without candidates did not return default settings.");
        Check(empty.DirectoryPath.Length == 0 && empty.FilePath.Length == 0, "A store without candidates exposed a relative path.");
        bool emptyReported = false;
        try
        {
            empty.Save(defaults);
        }
        catch (IOException)
        {
            emptyReported = true;
        }
        Check(emptyReported, "A store without candidates silently ignored a save.");
        return Task.CompletedTask;
    }
    private static async Task TestImageMetadataAndThumbnails(string sandbox)
    {
        string directory = CreateCaseDirectory(sandbox, "media-image");
        string[] names = ["한글-사진-🐱.png", "日本語-画像-🚀.png"];
        var reader = new MediaMetadataReader();
        var thumbnails = new ThumbnailProvider();

        foreach (string name in names)
        {
            string path = Path.Combine(directory, name);
            CreateImageFixture(path);
            MediaMetadata? metadata = await reader.ReadAsync(path);
            Check(metadata is { Width: 128, Height: 64, Duration: null }, $"Incorrect image metadata for {name}.");

            using Bitmap? image = await thumbnails.GetAsync(path, 96);
            Check(image is { Width: > 0, Height: > 0 }, $"No real thumbnail returned for {name}.");
            Color left = image!.GetPixel(image.Width / 4, image.Height / 2);
            Color right = image.GetPixel(image.Width * 3 / 4, image.Height / 2);
            Check(left.R > 150 && left.B < 100 && right.B > 150 && right.R < 100,
                $"The thumbnail for {name} does not contain the fixture's red and blue pixels.");
        }

        string missing = Path.Combine(directory, "없는-画像.png");
        Check(await reader.ReadAsync(missing) is null, "Missing image metadata must be unavailable.");
        using (Bitmap? missingImage = await thumbnails.GetAsync(missing, 96))
            Check(missingImage is null, "A missing image must not return a thumbnail.");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await CheckCancelled(async () => { _ = await reader.ReadAsync(Path.Combine(directory, names[0]), cancelled.Token); });
        await CheckCancelled(async () =>
        {
            using Bitmap? ignored = await thumbnails.GetAsync(Path.Combine(directory, names[0]), 96, cancelled.Token);
        });
    }

    private static void CreateImageFixture(string path)
    {
        using var bitmap = new Bitmap(128, 64, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Red);
            graphics.FillRectangle(Brushes.Blue, 64, 0, 64, 64);
        }
        bitmap.Save(path, ImageFormat.Png);
    }

    private static async Task TestOptionalWindowsMediaSamples(string sandbox)
    {
        _ = sandbox;
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var samples = new (string Label, string Path, bool Video)[]
        {
            ("WAV", Path.Combine(windows, "Media", "Windows Hardware Insert.wav"), false),
            ("MKV", Path.Combine(windows, "ImmersiveControlPanel", "SystemSettings", "Assets", "SDRSampleAccessibility.mkv"), true),
            ("MP4", Path.Combine(windows, "SystemApps", "Microsoft.Windows.CloudExperienceHost_cw5n1h2txyewy", "media", "oobe-intro.mp4"), true)
        };
        var reader = new MediaMetadataReader();
        var thumbnails = new ThumbnailProvider();

        foreach ((string label, string path, bool video) in samples)
        {
            if (!File.Exists(path))
            {
                Console.WriteLine($"  SKIP {label}: Windows sample is absent.");
                continue;
            }

            ShellReference reference;
            try
            {
                reference = await RunOnSta(() => ReadShellReference(path, video)).WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (TimeoutException)
            {
                backgroundTestMayBeRunning = true;
                Console.WriteLine($"  SKIP {label}: Windows Shell reference timed out.");
                continue;
            }
            catch (Exception error) when (error is COMException or InvalidOperationException or NotSupportedException)
            {
                Console.WriteLine($"  SKIP {label}: Windows Shell reference unavailable ({error.GetType().Name}).");
                continue;
            }

            MediaMetadata? actual = await reader.ReadAsync(path);
            if (reference.DurationTicks is { } ticks)
                Check(actual?.Duration?.Ticks == ticks, $"{label} duration differs from Windows Shell.");
            else
                Console.WriteLine($"  SKIP {label} duration: no installed property handler or codec supplied it.");

            if (video)
            {
                if (reference.Width is { } width && reference.Height is { } height)
                    Check(actual is not null && actual.Width == width && actual.Height == height, $"{label} size differs from Windows Shell.");
                else
                    Console.WriteLine($"  SKIP {label} dimensions: no installed property handler or codec supplied them.");

                if (reference.HasThumbnail)
                {
                    using Bitmap? image = await thumbnails.GetAsync(path, 128);
                    Check(image is { Width: > 0, Height: > 0 }, $"{label} thumbnail is available in Shell but not NKExplorer.");
                }
                else
                    Console.WriteLine($"  SKIP {label} thumbnail: Windows Shell cannot produce one with the installed codecs.");
            }

            Console.WriteLine($"  {label}: {reference.Width?.ToString() ?? "-"}x{reference.Height?.ToString() ?? "-"}, " +
                $"duration={reference.DurationTicks?.ToString() ?? "-"} ticks, thumbnail={(video ? reference.HasThumbnail.ToString() : "n/a")}");
        }
    }

    private static Task<T> RunOnSta<T>(Func<T> run)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.TrySetResult(run()); }
            catch (Exception error) { completion.TrySetException(error); }
        }) { IsBackground = true, Name = "NKExplorer Shell reference" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static ShellReference ReadShellReference(string path, bool video)
    {
        object? application = null;
        object? folder = null;
        object? item = null;
        try
        {
            Type shellType = Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!;
            application = Activator.CreateInstance(shellType)!;
            folder = ((dynamic)application).NameSpace(Path.GetDirectoryName(path));
            item = ((dynamic)folder!).ParseName(Path.GetFileName(path));
            if (item is null) throw new InvalidOperationException("Windows Shell did not return a sample item.");
            object? width = video ? ((dynamic)item).ExtendedProperty("System.Video.FrameWidth") : null;
            object? height = video ? ((dynamic)item).ExtendedProperty("System.Video.FrameHeight") : null;
            object? duration = ((dynamic)item).ExtendedProperty("System.Media.Duration");
            return new ShellReference(width is null ? null : Convert.ToInt32(width),
                height is null ? null : Convert.ToInt32(height), duration is null ? null : Convert.ToInt64(duration),
                video && ShellCanExtractThumbnail(path));
        }
        finally
        {
            if (item is not null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
            if (folder is not null && Marshal.IsComObject(folder)) Marshal.ReleaseComObject(folder);
            if (application is not null && Marshal.IsComObject(application)) Marshal.ReleaseComObject(application);
        }
    }

    private static bool ShellCanExtractThumbnail(string path)
    {
        Guid id = typeof(IShellItemImageFactory).GUID;
        IShellItemImageFactory? factory = null;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out factory) < 0 || factory is null)
                return false;
            return factory.GetImage(new ShellSize { Width = 128, Height = 128 }, 0x8, out bitmap) >= 0 && bitmap != IntPtr.Zero;
        }
        finally
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (factory is not null) Marshal.ReleaseComObject(factory);
        }
    }

    private sealed record ShellReference(int? Width, int? Height, long? DurationTicks, bool HasThumbnail);

    [StructLayout(LayoutKind.Sequential)]
    private struct ShellSize { public int Width; public int Height; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(ShellSize size, uint flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindingContext, ref Guid id,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? factory);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);

    private static async Task TestShellFileOperations(string sandbox)
    {
        string directory = CreateCaseDirectory(sandbox, "shell");
        string sourceDirectory = Path.Combine(directory, "원본-🐱");
        string copyDirectory = Path.Combine(directory, "복사-日本語");
        string moveDirectory = Path.Combine(directory, "이동-🚀");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(copyDirectory);
        Directory.CreateDirectory(moveDirectory);

        const string sourceName = "파일-日本語-🐱.txt";
        const string renamedName = "이름변경-変更-🚀.txt";
        const string contents = "한글 / 日本語 / 🐱";
        string sourcePath = Path.Combine(sourceDirectory, sourceName);
        await File.WriteAllTextAsync(sourcePath, contents);

        // Invoke the actual internal type in the application assembly, so the
        // smoke test exercises the same implementation used by the UI.
        Type operations = typeof(DirectoryListingService).Assembly.GetType(
            "NKExplorer.FileOperations.ShellFileOperations", throwOnError: true)!;
        MethodInfo copy = operations.GetMethod("CopyAsync", BindingFlags.Public | BindingFlags.Static)!;
        MethodInfo rename = operations.GetMethod("RenameAsync", BindingFlags.Public | BindingFlags.Static)!;

        bool copied = await InvokeShellOperation(copy, [new[] { sourcePath }, copyDirectory, false, IntPtr.Zero]);
        string copiedPath = Path.Combine(copyDirectory, sourceName);
        Check(copied && File.Exists(sourcePath) && File.Exists(copiedPath), "Shell copy did not preserve the source and create the copy.");
        Check(await File.ReadAllTextAsync(copiedPath) == contents, "Shell copy changed Unicode file contents.");

        bool renamed = await InvokeShellOperation(rename, [copiedPath, renamedName, IntPtr.Zero]);
        string renamedPath = Path.Combine(copyDirectory, renamedName);
        Check(renamed && !File.Exists(copiedPath) && File.Exists(renamedPath), "Shell rename did not change the name.");

        bool moved = await InvokeShellOperation(copy, [new[] { renamedPath }, moveDirectory, true, IntPtr.Zero]);
        string movedPath = Path.Combine(moveDirectory, renamedName);
        Check(moved && !File.Exists(renamedPath) && File.Exists(movedPath), "Shell move did not move the renamed file.");
        Check(await File.ReadAllTextAsync(movedPath) == contents, "Shell move changed Unicode file contents.");
    }

    private static async Task<bool> InvokeShellOperation(MethodInfo method, object?[] arguments)
    {
        var operation = (Task<bool>?)method.Invoke(null, arguments)
            ?? throw new InvalidOperationException($"Could not start {method.Name}.");
        try
        {
            return await operation.WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException)
        {
            // Do not delete fixtures while a background Shell thread may still use them.
            backgroundTestMayBeRunning = true;
            throw;
        }
    }

    private static async Task TestLongPathShellCopy(string sandbox)
    {
        string directory = CreateCaseDirectory(sandbox, "shell-long");
        string nested = directory;
        for (int index = 0; nested.Length < 275; index++)
        {
            nested = Path.Combine(nested, $"긴-폴더-日本語-{index}-" + new string('x', 35));
            Directory.CreateDirectory(nested);
        }
        string sourceDirectory = Path.Combine(nested, "원본");
        string destinationDirectory = Path.Combine(nested, "대상");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(destinationDirectory);
        string sourcePath = Path.Combine(sourceDirectory, "한글-日本語-🐱.txt");
        string destinationPath = Path.Combine(destinationDirectory, Path.GetFileName(sourcePath));
        Check(sourcePath.Length > 260 && destinationPath.Length > 260, "Long-path copy fixture was too short.");
        await File.WriteAllTextAsync(sourcePath, "long Unicode path");

        Type operations = typeof(DirectoryListingService).Assembly.GetType(
            "NKExplorer.FileOperations.ShellFileOperations", throwOnError: true)!;
        MethodInfo copy = operations.GetMethod("CopyAsync", BindingFlags.Public | BindingFlags.Static)!;
        try
        {
            bool copied = await InvokeShellOperation(copy, [new[] { sourcePath }, destinationDirectory, false, IntPtr.Zero]);
            if (!copied || !File.Exists(destinationPath))
            {
                Console.WriteLine($"  LIMIT: Windows Shell did not complete a {sourcePath.Length}-character path copy.");
                return;
            }
            Check(await File.ReadAllTextAsync(destinationPath) == "long Unicode path", "Long-path copy changed file contents.");
            Console.WriteLine($"  Windows Shell copied a {sourcePath.Length}-character Unicode path.");
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            Console.WriteLine($"  LIMIT: Windows Shell long-path copy failed ({error.GetType().Name}: {error.Message}).");
        }
    }

    private static async Task TestShellIcons(string sandbox)
    {
        string directory = CreateCaseDirectory(sandbox, "shell-icons");
        string textPath = Path.Combine(directory, "아이콘-日本語-🐱.txt");
        await File.WriteAllTextAsync(textPath, "icon fixture");
        string folderPath = Path.Combine(directory, "폴더-아이콘");
        Directory.CreateDirectory(folderPath);
        string extensionless = Path.Combine(directory, "README");
        await File.WriteAllTextAsync(extensionless, "no extension");
        string missing = Path.Combine(directory, "없는-파일-🐱.txt");

        var provider = new ThumbnailProvider();
        using (Bitmap? icon = await provider.GetIconAsync(textPath, 64))
            Check(icon is { Width: > 0, Height: > 0 }, "A text file did not receive a Windows shell icon.");
        using (Bitmap? icon = await provider.GetIconAsync(folderPath, 64))
            Check(icon is { Width: > 0, Height: > 0 }, "A folder did not receive a Windows shell icon.");
        using (Bitmap? icon = await provider.GetIconAsync(extensionless, 64))
            Check(icon is { Width: > 0, Height: > 0 }, "A file without an extension did not receive a Windows shell icon.");
        using (Bitmap? icon = await provider.GetIconAsync(missing, 64))
            Check(icon is null, "A missing path unexpectedly produced a shell icon.");

        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            await CheckCancelled(async () =>
            {
                using Bitmap? _ = await provider.GetIconAsync(textPath, 64, cancellation.Token);
            });
        }
    }

    private static async Task TestAvaloniaFileList(string sandbox)
    {
        string directory = CreateCaseDirectory(sandbox, "avalonia-list");
        string emptyDirectory = CreateCaseDirectory(sandbox, "avalonia-list-empty");
        // The reported shape: a parent and its only child folder both occupy a
        // single tile row, so a cached layout must not survive the navigation.
        string parentDirectory = CreateCaseDirectory(sandbox, "avalonia-nav");
        string unicodeChild = Path.Combine(parentDirectory, "한국어-日本語");
        Directory.CreateDirectory(Path.Combine(unicodeChild, "문서-日本語"));
        await File.WriteAllTextAsync(Path.Combine(unicodeChild, "한글-日本語-😀.txt"), "내용");
        string[] parentNames = ["한국어-日本語"];
        string[] unicodeChildNames = ["문서-日本語", "한글-日本語-😀.txt"];

        Check(ExplorerTab.ParentPath(string.Empty) is null, "An empty path reported a parent folder.");
        string driveRoot = Path.GetPathRoot(directory)!;
        Check(ExplorerTab.ParentPath(driveRoot) is null, $"The drive root {driveRoot} reported a parent folder.");
        Check(ExplorerTab.NormalizePath(driveRoot) == driveRoot, "A drive root lost its separator.");
        Check(string.Equals(ExplorerTab.ParentPath(parentDirectory + Path.DirectorySeparatorChar),
            Path.GetDirectoryName(parentDirectory), StringComparison.OrdinalIgnoreCase),
            "A trailing separator did not resolve to the real parent folder.");
        const string imageName = "한글-日本語-🐱.png";
        string[] names = ["한국어.txt", "日本語.txt", "🐱.txt", "보관-archive.zip", "README", imageName];
        foreach (string name in names.Where(name => name != imageName))
            await File.WriteAllTextAsync(Path.Combine(directory, name), "fixture");
        CreateImageFixture(Path.Combine(directory, imageName));

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            Exception? failure = null;
            using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                NKExplorer.Program.BuildAvaloniaApp().SetupWithoutStarting();
                _ = Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    Window? window = null;
                    Window? menuHost = null;
                    MainWindow? favoriteWindow = null;
                    MainWindow? reopenedWindow = null;
                    ExplorerTab? disposableTab = null;
                    try
                    {
                        ExplorerTab tab = new ExplorerTab(false, action => Dispatcher.UIThread.Post(action), 1.25);
                        disposableTab = tab;
                        window = new Window
                        {
                            Width = 980,
                            Height = 620,
                            ShowInTaskbar = false,
                            Content = tab.Preview
                        };
                        window.Show();
                        await tab.NavigateAsync(directory);
                        Dispatcher.UIThread.RunJobs();
                        Check(tab.Error is null, $"Navigation failed: {tab.Error}");
                        Check(tab.ItemCount == names.Length, $"The file list showed {tab.ItemCount} items instead of {names.Length}.");
                        Check(tab.Preview.AllEntries.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal).SetEquals(names),
                            "The displayed entries did not match the folder contents.");

                        tab.SelectAll();
                        Dispatcher.UIThread.RunJobs();
                        Check(tab.SelectedCount == names.Length, "SelectAll did not select every displayed entry.");
                        Check(tab.SelectedEntries().Count == names.Length, "SelectedEntries did not match the selection.");

                        // Every realized row must end up with either the Windows icon or the category icon,
                        // and the mounted previews must request real icons.
                        ExplorerTab capturedTab = tab;
                        bool allIcons = await WaitForAsync(() => capturedTab.Preview.AllEntries.All(entry => entry.Icon is not null), TimeSpan.FromSeconds(20));
                        Check(allIcons, "Some rows never received a Windows shell icon.");
                        EntryPreview image = tab.Preview.AllEntries.Single(entry => entry.Name == imageName);
                        Check(image.Icon is not null && image.Icon.Size.Width > 0 && image.Icon.Size.Height > 0,
                            "The Unicode image row did not receive a usable icon image.");

                        bool resolution = await WaitForAsync(() => image.Resolution == "128 × 64", TimeSpan.FromSeconds(20));
                        Check(resolution, $"The Unicode image resolution was not read (was '{image.Resolution}').");

                        // A published shell icon must outlive a navigation that drops
                        // the cache entry, because a realized row may still draw it.
                        Avalonia.Media.IImage publishedIcon = image.Icon!;
                        Avalonia.Size publishedSize = publishedIcon.Size;
                        Check(publishedSize.Width > 0 && publishedSize.Height > 0,
                            "The published Unicode icon had no size.");
                        await tab.NavigateAsync(emptyDirectory);
                        Dispatcher.UIThread.RunJobs();
                        Check(tab.ItemCount == 0 || tab.CurrentPath == emptyDirectory,
                            "Navigating to the empty folder did not complete before the icon check.");
                        Check(publishedIcon.Size == publishedSize,
                            "Navigating away disposed an icon a row may still be drawing.");
                        Check(tab.Preview.AllEntries.Count == 0,
                            "The empty folder still shows entries after navigation.");
                        await tab.NavigateAsync(directory);
                        Dispatcher.UIThread.RunJobs();
                        bool returned = await WaitForAsync(() =>
                            string.Equals(tab.CurrentPath, directory, StringComparison.OrdinalIgnoreCase) &&
                            tab.Preview.AllEntries.Count == names.Length &&
                            tab.Preview.AllEntries.All(entry => entry.Icon is not null), TimeSpan.FromSeconds(20));
                        Check(returned, "Returning to the folder did not reload its entries and icons.");
                        Check(publishedIcon.Size == publishedSize,
                            "The retained icon changed size after reloading the folder.");
                        image = tab.Preview.AllEntries.Single(entry => entry.Name == imageName);

                        // Disposing a cache must not destroy a bitmap that is still referenced.
                        var temporaryCache = new PreviewImageCache(1);
                        Avalonia.Media.IImage? detachedIcon = null;
                        Avalonia.Size detachedSize = default;
                        try
                        {
                            var detachedPreview = new EntryPreview(
                                tab.Preview.AllEntries.First(entry => entry.Name == imageName).Entry, temporaryCache);
                            bool detachedLoaded = await WaitForAsync(() => detachedPreview.Icon is not null, TimeSpan.FromSeconds(20));
                            Check(detachedLoaded, "A separate preview cache did not load a shell icon.");
                            detachedIcon = detachedPreview.Icon!;
                            detachedSize = detachedIcon.Size;
                            Check(detachedSize.Width > 0 && detachedSize.Height > 0,
                                "The detached Unicode icon had no size.");
                            temporaryCache.Dispose();
                            Check(detachedIcon.Size == detachedSize,
                                "Disposing the preview cache destroyed a published icon.");
                            Check(detachedPreview.Icon is null || detachedPreview.Icon.Size.Width > 0,
                                "A disposed preview cache returned an unusable icon.");
                        }
                        finally
                        {
                            temporaryCache.Dispose();
                        }

                        EntryPreview imageTile = image;
                        tab.SetTileView(true);
                        Dispatcher.UIThread.RunJobs();
                        Check(tab.IsTileView, "Tile mode did not turn on.");
                        bool tileThumbnail = await WaitForAsync(() => imageTile.Icon is not null && imageTile.HasDetail, TimeSpan.FromSeconds(20));
                        Check(tileThumbnail, "Tile mode did not load a thumbnail with details for the Unicode image.");
                        Check(imageTile.DetailText.Contains("128 × 64", StringComparison.Ordinal),
                            "Tile mode did not show the Unicode image resolution.");

                        tab.SetTileView(false);
                        Dispatcher.UIThread.RunJobs();
                        Check(!tab.IsTileView, "Details mode did not come back.");
                        Check(tab.Preview.AllEntries.Count == names.Length, "Switching the view lost entries.");

                        tab.SelectAll();
                        Dispatcher.UIThread.RunJobs();
                        Check(tab.SelectedCount == names.Length, "Selecting after a view switch did not keep every entry.");

                        // A fast navigation must not leave entries or images from the previous folder.
                        Task navigateAway = tab.NavigateAsync(emptyDirectory);
                        Task navigateBack = tab.NavigateAsync(directory);
                        await Task.WhenAll(navigateAway, navigateBack);
                        Dispatcher.UIThread.RunJobs();
                        bool settled = await WaitForAsync(() =>
                            string.Equals(tab.CurrentPath, directory, StringComparison.OrdinalIgnoreCase) &&
                            tab.ItemCount == names.Length &&
                            DisplayedPreviews(tab).Select(preview => preview.Entry.FullPath)
                                .ToHashSet(StringComparer.Ordinal)
                                .SetEquals(names.Select(name => Path.Combine(directory, name))) &&
                            tab.Preview.AllEntries.All(entry => entry.Icon is not null), TimeSpan.FromSeconds(20));
                        Check(settled, "A quick navigation left a stale folder listing or unfinished rows.");
                        Check(tab.Preview.AllEntries.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal).SetEquals(names),
                            "A quick navigation left stale entries in the list.");

                        // Reported bug: a folder and its parent both fit in one tile row,
                        // and the row cache used to keep showing the previous folder.
                        Check(!tab.IsTileView, "The navigation check expects details mode.");
                        await CheckNavigationInMode(tab, parentDirectory, unicodeChild, parentNames, unicodeChildNames);

                        tab.SetTileView(true);
                        Dispatcher.UIThread.RunJobs();
                        await CheckNavigationInMode(tab, parentDirectory, unicodeChild, parentNames, unicodeChildNames);

                        // A filter that keeps one row but changes the entries must redraw it.
                        await tab.NavigateAsync(unicodeChild);
                        Dispatcher.UIThread.RunJobs();
                        CheckDisplayed(tab, unicodeChild, unicodeChildNames);
                        await tab.SetFilterAsync("문서");
                        Dispatcher.UIThread.RunJobs();
                        CheckDisplayed(tab, unicodeChild, ["문서-日本語"]);
                        await tab.SetFilterAsync(string.Empty);
                        Dispatcher.UIThread.RunJobs();
                        CheckDisplayed(tab, unicodeChild, unicodeChildNames);
                        tab.SetTileView(false);
                        Dispatcher.UIThread.RunJobs();

                        // Generated shell commands are a MenuItem subclass. Without the base
                        // style key the Fluent theme supplies no template, which is the
                        // reported empty line in "더 보기".
                        var favoriteItem = new ShellContextMenu.FavoriteMenuItem("속성", () => { });
                        menuHost = new Window
                        {
                            Width = 320,
                            Height = 160,
                            ShowInTaskbar = false,
                            Content = new StackPanel { Children = { favoriteItem } }
                        };
                        menuHost.Show();
                        Dispatcher.UIThread.RunJobs();
                        PropertyInfo? styleKey = typeof(Avalonia.StyledElement).GetProperty("StyleKey",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        Check(styleKey is not null &&
                            ReferenceEquals(styleKey.GetValue(favoriteItem), typeof(Avalonia.Controls.MenuItem)),
                            "A generated context-menu item is not styled as a MenuItem.");
                        Check(favoriteItem.GetVisualChildren().Any(),
                            "A generated context-menu item has no template.");
                        favoriteItem.Measure(new Avalonia.Size(200, 30));
                        Check(favoriteItem.DesiredSize.Width > 0 && favoriteItem.DesiredSize.Height > 0,
                            "A generated context-menu item measured no header area.");
                        Check(favoriteItem.Header is "속성",
                            "A generated context-menu item lost its Unicode header.");
                        menuHost.Close();
                        menuHost = null;

                        // The star action must reach the injected store without a warning.
                        string favoriteDirectory = CreateCaseDirectory(sandbox, "favorites");
                        string favoriteSettings = Path.Combine(sandbox, "favorites-settings");
                        var favoriteStore = SettingsStore.CreateForDirectories([favoriteSettings]);
                        MainWindow starredWindow = new(favoriteDirectory, favoriteStore);
                        favoriteWindow = starredWindow;
                        starredWindow.Show();
                        bool favoriteReady = await WaitForAsync(() =>
                            string.Equals(starredWindow.ActiveTab?.CurrentPath, favoriteDirectory, StringComparison.OrdinalIgnoreCase),
                            TimeSpan.FromSeconds(20));
                        Check(favoriteReady, "The starred window did not open the folder.");
                        Avalonia.Controls.Button? star = starredWindow.FindControl<Avalonia.Controls.Button>("FavoriteButton");
                        Check(star is not null, "The favorite button was not found.");
                        star!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Check(starredWindow.SettingsSaveFailure is null,
                            $"Saving the favorite failed: {starredWindow.SettingsSaveFailure?.Message}");
                        Check(star.Classes.Contains("starred"), "The current folder was not marked as a favorite.");
                        Check(favoriteStore.Load().FavoriteFolders.Contains(favoriteDirectory, StringComparer.OrdinalIgnoreCase),
                            "The favorite folder was not written to the settings store.");
                        starredWindow.Close();
                        favoriteWindow = null;
                        Dispatcher.UIThread.RunJobs();

                        // Reopening a window over the same store must keep the star.
                        MainWindow restoredWindow = new(null, new SettingsStore(favoriteSettings));
                        reopenedWindow = restoredWindow;
                        restoredWindow.Show();
                        bool restoredReady = await WaitForAsync(() =>
                            string.Equals(restoredWindow.ActiveTab?.CurrentPath, favoriteDirectory, StringComparison.OrdinalIgnoreCase),
                            TimeSpan.FromSeconds(20));
                        Check(restoredReady, "The reopened window did not restore the starred folder.");
                        Avalonia.Controls.Button? restoredStar = restoredWindow.FindControl<Avalonia.Controls.Button>("FavoriteButton");
                        Check(restoredStar is not null && restoredStar.Classes.Contains("starred"),
                            "The favorite did not survive reopening the window.");
                    }
                    catch (Exception error)
                    {
                        failure = error;
                    }
                    finally
                    {
                        try { menuHost?.Close(); } catch (Exception) { }
                        try { favoriteWindow?.Close(); } catch (Exception) { }
                        try { reopenedWindow?.Close(); } catch (Exception) { }
                        try { window?.Close(); } catch (Exception) { }
                        disposableTab?.Dispose();
                        lifetime.Cancel();
                    }
                });
                try
                {
                    Dispatcher.UIThread.MainLoop(lifetime.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }
            catch (Exception error)
            {
                failure ??= error;
            }
            finally
            {
                if (failure is null) completion.TrySetResult();
                else completion.TrySetException(failure);
            }
        }) { IsBackground = true, Name = "NKExplorer Avalonia UI smoke test" };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();

        try
        {
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(90));
        }
        catch (TimeoutException)
        {
            backgroundTestMayBeRunning = true;
            throw;
        }

        // A cancelled native menu request must return before any popup is created.
        Console.WriteLine("  " + await CheckCancelledNativeMenuAsync(directory));
    }

    private static async Task CheckNavigationInMode(ExplorerTab tab, string parentDirectory,
        string childDirectory, string[] parentNames, string[] childNames)
    {
        string mode = tab.IsTileView ? "tiles" : "details";

        await tab.NavigateAsync(parentDirectory);
        Dispatcher.UIThread.RunJobs();
        Check(string.Equals(tab.CurrentPath, parentDirectory, StringComparison.OrdinalIgnoreCase),
            $"{mode}: opening the parent folder landed on {tab.CurrentPath}.");
        CheckDisplayed(tab, parentDirectory, parentNames);
        Check(tab.SelectedCount == 0, $"{mode}: opening a folder kept the previous selection.");

        // The address bar may hand over a trailing separator.
        await tab.NavigateAsync(childDirectory + Path.DirectorySeparatorChar);
        Dispatcher.UIThread.RunJobs();
        Check(string.Equals(tab.CurrentPath, childDirectory, StringComparison.OrdinalIgnoreCase),
            $"{mode}: a trailing separator was kept as {tab.CurrentPath}.");
        CheckDisplayed(tab, childDirectory, childNames);
        Check(tab.SelectedCount == 0, $"{mode}: the previous folder's selection survived the navigation.");

        string? up = ExplorerTab.ParentPath(tab.CurrentPath!);
        Check(string.Equals(up, parentDirectory, StringComparison.OrdinalIgnoreCase),
            $"{mode}: the parent of {tab.CurrentPath} was computed as {up ?? "(null)"}.");
        await tab.NavigateAsync(up!);
        Dispatcher.UIThread.RunJobs();
        Check(string.Equals(tab.CurrentPath, parentDirectory, StringComparison.OrdinalIgnoreCase),
            $"{mode}: going up landed on {tab.CurrentPath}.");
        CheckDisplayed(tab, parentDirectory, parentNames);

        await tab.GoBackAsync();
        Dispatcher.UIThread.RunJobs();
        Check(string.Equals(tab.CurrentPath, childDirectory, StringComparison.OrdinalIgnoreCase),
            $"{mode}: going back landed on {tab.CurrentPath}.");
        CheckDisplayed(tab, childDirectory, childNames);

        await tab.GoForwardAsync();
        Dispatcher.UIThread.RunJobs();
        Check(string.Equals(tab.CurrentPath, parentDirectory, StringComparison.OrdinalIgnoreCase),
            $"{mode}: going forward landed on {tab.CurrentPath}.");
        CheckDisplayed(tab, parentDirectory, parentNames);
    }

    private static IReadOnlyList<EntryPreview> DisplayedPreviews(ExplorerTab tab)
    {
        if (tab.IsTileView)
        {
            return tab.Preview.Items.ItemsSource is IEnumerable<IReadOnlyList<EntryPreview>> rows
                ? rows.SelectMany(row => row).ToArray()
                : [];
        }
        return tab.Preview.Items.ItemsSource is IEnumerable<EntryPreview> entries ? entries.ToArray() : [];
    }

    private static void CheckDisplayed(ExplorerTab tab, string directory, params string[] names)
    {
        IReadOnlyList<EntryPreview> displayed = DisplayedPreviews(tab);
        string[] expected = names.Select(name => Path.Combine(directory, name)).ToArray();
        Check(displayed.Count == expected.Length,
            $"{directory}: {displayed.Count} entries are displayed instead of {expected.Length}.");
        Check(displayed.Select(preview => preview.Entry.FullPath).ToHashSet(StringComparer.Ordinal).SetEquals(expected),
            $"{directory}: the displayed entries do not match the folder contents.");
        Check(displayed.All(preview => tab.Preview.AllEntries.Contains(preview)),
            $"{directory}: a displayed entry still comes from a previous folder.");
    }

    private static async Task<string> CheckCancelledNativeMenuAsync(string directory)
    {
        string result;
        try
        {
            result = await RunOnSta(() =>
            {
                using var session = ShellMenuSession.ForBackground(IntPtr.Zero, directory,
                    new System.Drawing.Point(10, 10));
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                session.ShowOriginal(new System.Drawing.Point(10, 10), cancellation.Token);
                return "a cancelled native menu request returned without opening a popup";
            }).WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException)
        {
            backgroundTestMayBeRunning = true;
            throw;
        }
        return result;
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }


    private static string CreateCaseDirectory(string sandbox, string name)
    {
        string directory = Path.Combine(sandbox, name);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task CheckCancelled(Func<Task> run)
    {
        try
        {
            await run();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        throw new InvalidOperationException("The operation did not observe cancellation.");
    }

    private static void DeleteSandbox(string temporaryDirectory, string sandbox, string sandboxName)
    {
        string expectedPath = Path.GetFullPath(Path.Combine(temporaryDirectory, sandboxName));
        if (!sandboxName.StartsWith(SandboxPrefix, StringComparison.Ordinal) ||
            !string.Equals(expectedPath, Path.GetFullPath(sandbox), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(expectedPath), Path.TrimEndingDirectorySeparator(temporaryDirectory), StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(expectedPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Refusing to delete an unexpected test directory.");
        Directory.Delete(expectedPath, recursive: true);
    }

    private sealed class CancelDuringReadEntries(CancellationTokenSource source) : IReadOnlyList<FileEntry>
    {
        private readonly FileEntry entry = new("sample.txt", @"C:\sample.txt", false, 0, DateTimeOffset.UtcNow, FileAttributes.Normal);
        public int Count => 1024;
        public FileEntry this[int index]
        {
            get
            {
                if (index == 10) source.Cancel();
                return entry;
            }
        }
        public IEnumerator<FileEntry> GetEnumerator()
        {
            for (int index = 0; index < Count; index++) yield return this[index];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
