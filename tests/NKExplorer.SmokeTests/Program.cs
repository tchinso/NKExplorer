using System.Collections;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NKExplorer.Configuration;
using NKExplorer.UI;
using NKExplorer.Core;
using NKExplorer.Diagnostics;
using NKExplorer.FileOperations;
using NKExplorer.Media;
using NKExplorer.Shell;
using Button = Avalonia.Controls.Button;
using MenuItem = Avalonia.Controls.MenuItem;

namespace NKExplorer.SmokeTests;

internal static class Program
{
    private const string SandboxPrefix = "NKExplorer-SmokeTests-";
    private static bool backgroundTestMayBeRunning;

    private static async Task<int> Main(string[] args)
    {
        if (DiagnosticMonitor.IsInvocation(args)) return DiagnosticMonitor.Run(args);
        if (ShellMenuHost.IsInvocation(args))
        {
            DebugLog.InitializeWorker("Shell menu worker");
            try { return ShellMenuHost.Run(); }
            finally { DebugLog.Shutdown(); }
        }
        if (args.Length == 1 && args[0] == "--nk-shell-crash-probe")
        {
            _ = Console.ReadLine();
            Environment.Exit(unchecked((int)0xC0000409));
        }
        if (args.Length == 1 && args[0] == "--nk-shell-command-probe")
        {
            _ = Console.ReadLine();
            Console.WriteLine(JsonSerializer.Serialize(new ShellMenuMessage("ready", Entries:
                [new ShellMenuEntry("verb:copy", "복사", 1, true, false, [])])));
            ShellMenuMessage? command = JsonSerializer.Deserialize<ShellMenuMessage>(Console.ReadLine() ?? "");
            if (command?.Type != "invoke" || command.Command != 1 || command.AppVerbs?.Contains("copy") != true) return 2;
            Console.WriteLine(JsonSerializer.Serialize(new ShellMenuMessage("app", Verb: "copy")));
            Console.WriteLine(JsonSerializer.Serialize(new ShellMenuMessage("done")));
            return 0;
        }
        if (args.Length == 2 && args[0] == "--nk-diagnostic-parent-probe")
        {
            DebugLog.InitializeMain(true, args[1]);
            DiagnosticMonitor.Enable();
            DebugLog.Event("probe", "Parent is exiting without managed cleanup.");
            Environment.Exit(unchecked((int)0xC0000005));
        }
        if (args.Length >= 3 && args[0] == "--nk-shell-selection-probe")
            return ShellDiagnosticsTests.RunSelectionProbe(args[1], args[2..]);

        if (TransferWorker.IsWorkerInvocation(args))
        {
            DebugLog.InitializeWorker();
            try { return TransferWorker.Run(); }
            finally { DebugLog.Shutdown(); }
        }
        if (args.Length == 1 && args[0] == "--nk-debug-worker-probe")
        {
            DebugLog.InitializeWorker();
            Console.WriteLine("ready");
            string? line;
            while ((line = Console.ReadLine()) is not null)
            {
                DebugLog.Event("worker-probe", line);
                Console.WriteLine("ack");
            }
            DebugLog.Shutdown();
            return 0;
        }
        if (args.Length == 2 && args[0] == "--nk-transfer-parent")
        {
            // Test helper only: keeps a requesting parent alive so another test
            // can kill it while its independent transfer worker continues.
            TransferRequest request = JsonSerializer.Deserialize<TransferRequest>(
                File.ReadAllText(args[1]), TransferJson.Protocol)!;
            _ = TransferWorker.ExecuteAsync(request).GetAwaiter().GetResult();
            Thread.Sleep(Timeout.Infinite);
        }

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
                ("Recent directories cache", TestRecentDirectories),
                ("Dot names and Windows hidden attributes", TestHiddenFiles),
                ("Snapshot search and sorting", TestSnapshotSearchAndSort),
                ("Media column sorting", TestMediaColumnSorting),
                ("Recursive directory index", TestDirectoryIndex),
                ("Index session cache and invalidation", TestDirectoryIndexCache),
                ("Retained index roots, exclusions and lifetimes", IndexRetentionTests.TestNestedRootsAndLifetimes),
                ("NTFS acceleration strategy", _ => { NtfsIndexTests.TestIndexStrategy(); return Task.CompletedTask; }),
                ("NTFS USN and layout parsing", _ => { NtfsIndexTests.TestNtfsVolumeParsing(); return Task.CompletedTask; }),
                ("NTFS volume pass and fallback", NtfsIndexTests.TestVolumeFallback),
                ("Cancellation and directory errors", TestCancellationAndErrors),
                ("Settings Unicode persistence and invalid JSON recovery", TestSettings),
                ("Settings fallback across profile locations", TestSettingsFallback),
                ("Preference model and recent history persistence", PreferencesTests.TestPreferencesAndHistory),
                ("Debug logging and live worker switch", DebugLogTests.RunAsync),
                ("Diagnostic process monitor and Windows events", DiagnosticMonitorTests.RunAsync),
                ("Real shell menu diagnostic trace", ShellDiagnosticsTests.RunAsync),
                ("Isolated shell menus and native crash recovery", ShellDiagnosticsTests.RunIsolationAsync),
                ("Framework COM shell extension compatibility", FrameworkShellIntegrationTests.RunAsync),
                ("Preview bitmap store byte budget", PreferencesTests.TestBitmapStoreBudget),
                ("Long path policy and managed operations", PathAndClickTests.TestLongPathPolicyAndOperations),
                ("Windows long-path registry preference", LongPathRegistryTests.RunAsync),
                ("Administrator elevation decision", AdministratorLaunchTests.TestElevationDecision),
                ("Retired admin commands, settings and menu", AdministratorLaunchTests.TestRetiredCommandsAndSettingsMenu),
                ("Listing sort boundaries, pooling and index search", ListingPerformanceTests.TestSortingAndIndexBoundaries),
                ("Split workspace drop policy and layouts", SplitViewTests.TestDropPolicy),
                ("Windows Shell copy, move and rename", TestShellFileOperations),
                ("Windows Shell long-path copy capability", TestLongPathShellCopy),
                ("Transfer coordinator close and concurrency rules", _ => TransferTests.TestCoordinator()),
                ("Transfer journals and worker process", TransferTests.TestJournalAndWorker),
                ("Long-path staged copy and cleanup", TransferTests.TestLongPathStaging),
                ("Transfer worker survives requesting parent exit", TransferTests.TestParentExitDoesNotStopTransfer),
                ("Archive structure inspection", ArchiveInspectionTests.TestFormatsAndFixtures),
                ("Archive resolution and recursive scan", ArchiveScanTests.TestResolutionAndScan),
                ("NKHash and file/folder verification", VerificationTests.TestNkHashAndService),
                ("Unicode image metadata and thumbnails", TestImageMetadataAndThumbnails),
                ("Optional Windows audio and video samples", TestOptionalWindowsMediaSamples),
                ("Windows shell icons for files and folders", TestShellIcons),
                ("Avalonia file list, icons, views and quick navigation", TestAvaloniaFileList)
            };
            IEnumerable<(string Name, Func<string, Task> Run)> selectedCases = cases;
            if (args.Length == 2 && args[0] == "--only")
                selectedCases = cases.Where(item => item.Name.Contains(args[1], StringComparison.OrdinalIgnoreCase));
            var runCases = selectedCases.ToArray();
            if (runCases.Length == 0)
            {
                Console.Error.WriteLine("No smoke test name matched the --only filter.");
                return 1;
            }
            int failures = 0;
            foreach ((string name, Func<string, Task> run) in runCases)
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

            Console.WriteLine($"{runCases.Length - failures}/{runCases.Length} tests passed.");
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

    private static Task TestRecentDirectories(string sandbox)
    {
        var recent = new RecentDirectories();
        for (int index = 0; index < 25; index++)
            recent.Record(Path.Combine(sandbox, $"folder-{index:D2}"));
        Check(recent.Items.Count == RecentDirectories.DefaultCapacity, "The recent list exceeded its limit.");
        Check(recent.Items[0] == Path.Combine(sandbox, "folder-24"), "The newest folder was not first.");
        Check(recent.Items[^1] == Path.Combine(sandbox, "folder-05"), "The oldest folders were not dropped.");

        recent.Record(Path.Combine(sandbox, "folder-10"));
        Check(recent.Items.Count == RecentDirectories.DefaultCapacity && recent.Items[0] == Path.Combine(sandbox, "folder-10"),
            "Revisiting a folder did not move it to the front.");

        recent.Record(Path.Combine(sandbox, "folder-24") + Path.DirectorySeparatorChar);
        Check(recent.Items.Count == RecentDirectories.DefaultCapacity &&
            recent.Items[0] == ExplorerTab.NormalizePath(Path.Combine(sandbox, "folder-24")) &&
            recent.Items.Count(item => string.Equals(item, recent.Items[0], StringComparison.OrdinalIgnoreCase)) == 1,
            "A trailing separator created a duplicate recent entry.");

        string? root = Path.GetPathRoot(sandbox);
        if (root is not null)
        {
            recent.Record(root);
            Check(recent.Items[0] == ExplorerTab.NormalizePath(root), "A drive root lost its separator in the recent list.");
        }

        recent.Record("   ");
        Check(recent.Items.Count == RecentDirectories.DefaultCapacity, "A blank recent path was recorded.");
        recent.Clear();
        Check(recent.Items.Count == 0, "Clearing the recent list left entries behind.");
        return Task.CompletedTask;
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

    private static async Task TestMediaColumnSorting(string sandbox)
    {
        string directory = CreateCaseDirectory(sandbox, "media-sort");
        DateTimeOffset stamp = new(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        FileEntry Entry(string name, bool isDirectory = false, long length = 0, string? folder = null) =>
            new(name, Path.Combine(folder ?? directory, name), isDirectory, isDirectory ? 0 : length, stamp,
                isDirectory ? FileAttributes.Directory : FileAttributes.Normal);

        string otherFolder = Path.Combine(directory, "other");
        var entries = new List<FileEntry>
        {
            Entry("folder-b", isDirectory: true),
            Entry("folder-a", isDirectory: true),
            Entry("hd.png", length: 10),
            Entry("fourk.png", length: 10),
            Entry("vertical.png", length: 10),
            Entry("hd-720.png", length: 10),
            Entry("unknown.png", length: 10),
            Entry("same.png", length: 10),
            Entry("same.png", length: 10, folder: otherFolder),
            Entry("zero.mp3", length: 10),
            Entry("short.mp3", length: 10),
            Entry("minute.mp3", length: 10),
            Entry("hour.mp3", length: 10),
            Entry("unknown.mp3", length: 10)
        };
        string PathOf(string name, string? folder = null) => Path.Combine(folder ?? directory, name);

        var keys = new Dictionary<string, MediaSortKey>(StringComparer.OrdinalIgnoreCase)
        {
            [PathOf("hd-720.png")] = new(1280, 720, null),
            [PathOf("hd.png")] = new(1920, 1080, null),
            [PathOf("vertical.png")] = new(1080, 1920, null),
            [PathOf("fourk.png")] = new(3840, 2160, null),
            [PathOf("same.png")] = new(800, 600, null),
            [PathOf("same.png", otherFolder)] = new(800, 600, null),
            [PathOf("zero.mp3")] = new(null, null, 0L),
            [PathOf("short.mp3")] = new(null, null, TimeSpan.FromSeconds(59).Ticks),
            [PathOf("minute.mp3")] = new(null, null, TimeSpan.FromMinutes(1).Ticks),
            [PathOf("hour.mp3")] = new(null, null, TimeSpan.FromHours(1).Ticks)
        };
        var folderSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            [PathOf("folder-a")] = 500,
            [PathOf("folder-b")] = 100
        };
        Func<string, long?> sizeOf = path => folderSizes.TryGetValue(path, out long value) ? value : null;
        var zeroAndUnknown = new List<FileEntry>
        {
            Entry("folder-a", isDirectory: true),
            Entry("folder-b", isDirectory: true),
            Entry("folder-c", isDirectory: true),
            Entry("empty.txt", length: 0),
            Entry("small.txt", length: 5)
        };
        var zeroDirectory = PathOf("folder-c");
        var zeroFile = PathOf("empty.txt");
        Func<string, long?> zeroSize = path =>
            path.Equals(PathOf("folder-a"), StringComparison.OrdinalIgnoreCase) ? 0
            : path.Equals(PathOf("folder-b"), StringComparison.OrdinalIgnoreCase) ? 5
            : null;
        var zeroContext = new DirectorySortContext { FolderSize = zeroSize };
        var service = new DirectoryListingService();
        async Task<List<string>> ZeroSorted(bool descending) =>
            (await service.FilterAndSortAsync(zeroAndUnknown, new DirectoryQuery
            {
                ShowHidden = true, SortBy = DirectorySortColumn.Size, Descending = descending, SortContext = zeroContext
            })).Select(entry => entry.Name).ToList();
        List<string> zeroAscending = await ZeroSorted(false);
        Check(zeroAscending.Take(3).SequenceEqual(new[] { "folder-a", "folder-b", "folder-c" }) &&
            zeroAscending.Skip(3).SequenceEqual(new[] { "empty.txt", "small.txt" }),
            "Size ascending treated an unknown folder total as zero: " + string.Join(",", zeroAscending));
        List<string> zeroDescending = await ZeroSorted(true);
        Check(zeroDescending.Take(3).SequenceEqual(new[] { "folder-b", "folder-a", "folder-c" }) &&
            zeroDescending.Skip(3).SequenceEqual(new[] { "small.txt", "empty.txt" }),
            "Size descending treated an unknown folder total as zero: " + string.Join(",", zeroDescending));
        _ = zeroFile;
        var context = new DirectorySortContext { MediaKeys = keys, FolderSize = sizeOf };

        async Task<List<string>> SortedNames(DirectorySortColumn column, bool descending)
        {
            List<FileEntry> sorted = await service.FilterAndSortAsync(entries, new DirectoryQuery
            {
                ShowHidden = true,
                SortBy = column,
                Descending = descending,
                SortContext = context
            });
            return sorted.Select(entry => entry.Name).ToList();
        }

        List<string> resolutionAscending = await SortedNames(DirectorySortColumn.Resolution, false);
        Check(resolutionAscending[0] == "folder-a" && resolutionAscending[1] == "folder-b",
            "Folders did not stay above files when sorting by resolution.");
        Check(resolutionAscending.Skip(2).Take(6).SequenceEqual(new[]
                { "same.png", "same.png", "hd-720.png", "vertical.png", "hd.png", "fourk.png" }),
            "Resolution ascending did not order by pixel count, width and height: " +
            string.Join(",", resolutionAscending));
        Check(resolutionAscending.Skip(8).All(name => name is not ("hd.png" or "hd-720.png" or "fourk.png" or "vertical.png" or "same.png")),
            "Unknown resolutions were not last.");
        List<string> resolutionPaths = (await service.FilterAndSortAsync(entries, new DirectoryQuery
        {
            ShowHidden = true, SortBy = DirectorySortColumn.Resolution, SortContext = context
        })).Skip(2).Where(entry => entry.Name == "same.png").Select(entry => entry.FullPath).ToList();
        Check(resolutionPaths.SequenceEqual(resolutionPaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase)),
            "Equal media values and names were not ordered by the full path.");

        List<string> resolutionDescending = await SortedNames(DirectorySortColumn.Resolution, true);
        Check(resolutionDescending[0] == "folder-a" && resolutionDescending[1] == "folder-b",
            "Folders did not stay above files in descending resolution order.");
        Check(resolutionDescending.Skip(2).Take(6).SequenceEqual(new[]
                { "fourk.png", "hd.png", "vertical.png", "hd-720.png", "same.png", "same.png" }),
            "Resolution descending did not reverse known values: " + string.Join(",", resolutionDescending));
        Check(resolutionDescending.Skip(8).All(name => name is not ("hd.png" or "hd-720.png" or "fourk.png" or "vertical.png" or "same.png")),
            "Unknown resolutions moved away from the end in descending order.");

        List<string> durationAscending = await SortedNames(DirectorySortColumn.Duration, false);
        Check(durationAscending[0] == "folder-a" && durationAscending[1] == "folder-b",
            "Folders did not stay above files when sorting by duration.");
        Check(durationAscending.Skip(2).Take(4).SequenceEqual(new[] { "zero.mp3", "short.mp3", "minute.mp3", "hour.mp3" }),
            "Duration ascending did not treat zero as known or order 59s, one minute and one hour: " +
            string.Join(",", durationAscending));
        List<string> durationDescending = await SortedNames(DirectorySortColumn.Duration, true);
        Check(durationDescending.Skip(2).Take(4).SequenceEqual(new[] { "hour.mp3", "minute.mp3", "short.mp3", "zero.mp3" }),
            "Duration descending did not reverse known values: " + string.Join(",", durationDescending));
        string[] durationOnly = { "zero.mp3", "short.mp3", "minute.mp3", "hour.mp3" };
        Check(durationAscending.Skip(6).All(name => !durationOnly.Contains(name)) &&
            durationDescending.Skip(6).All(name => !durationOnly.Contains(name)),
            "Unknown durations were not at the end in both directions.");

        List<string> sizeAscending = await SortedNames(DirectorySortColumn.Size, false);
        Check(sizeAscending[0] == "folder-b" && sizeAscending[1] == "folder-a",
            "Known folder totals were not used for the size column.");
        List<string> sizeDescending = await SortedNames(DirectorySortColumn.Size, true);
        Check(sizeDescending[0] == "folder-a" && sizeDescending[1] == "folder-b",
            "Known folder totals were not reversed in descending size order.");
    }

    private static async Task TestDirectoryIndex(string sandbox)
    {
        string root = CreateCaseDirectory(sandbox, "index-root");
        string sibling = CreateCaseDirectory(sandbox, "index-root-two");
        string left = Path.Combine(root, "left");
        string right = Path.Combine(root, "right");
        string deep = Path.Combine(root, "A", "B", "C");
        string empty = Path.Combine(root, "empty");
        string hiddenFolder = Path.Combine(root, ".hidden");
        Directory.CreateDirectory(left);
        Directory.CreateDirectory(right);
        Directory.CreateDirectory(deep);
        Directory.CreateDirectory(empty);
        Directory.CreateDirectory(hiddenFolder);
        string leftSame = Path.Combine(left, "same.txt");
        string rightSame = Path.Combine(right, "same.txt");
        string deepFile = Path.Combine(deep, "deep.txt");
        string hiddenSecret = Path.Combine(hiddenFolder, "secret.txt");
        string hiddenAttribute = Path.Combine(root, "attr-hidden.txt");
        string plain = Path.Combine(root, "plain.txt");
        await File.WriteAllBytesAsync(leftSame, new byte[3]);
        await File.WriteAllBytesAsync(rightSame, new byte[5]);
        await File.WriteAllBytesAsync(deepFile, new byte[7]);
        await File.WriteAllBytesAsync(hiddenSecret, new byte[11]);
        await File.WriteAllBytesAsync(hiddenAttribute, new byte[13]);
        await File.WriteAllBytesAsync(plain, new byte[17]);
        File.SetAttributes(hiddenAttribute, File.GetAttributes(hiddenAttribute) | FileAttributes.Hidden);
        await File.WriteAllBytesAsync(Path.Combine(sibling, "outside.txt"), new byte[19]);

        var service = new DirectoryIndexService();
        DirectoryIndexSnapshot snapshot = await service.BuildAsync(root);
        Check(snapshot.Root == ExplorerTab.NormalizePath(root), "The index root was not normalized.");
        Check(snapshot.IsComplete && snapshot.InaccessibleDirectoryCount == 0, "A readable tree was reported as incomplete.");
        Check(snapshot.FileCount == 6, $"The index captured {snapshot.FileCount} files instead of 6.");
        Check(snapshot.GetTotalSize(root) == 56, $"The root total was {snapshot.GetTotalSize(root)} instead of 56.");
        Check(snapshot.GetTotalSize(deep) == 7, "A nested folder total was not the sum of its files.");
        Check(snapshot.GetTotalSize(empty) == 0, "An empty folder did not report a zero total.");
        Check(snapshot.IsIndexedFolder(empty) && !snapshot.IsIndexedFolder(sibling),
            "The index reported a folder outside its root as indexed.");

        List<FileEntry> same = snapshot.Search(root, "same", showHidden: false);
        Check(same.Count == 2 && same.Select(entry => entry.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals([leftSame, rightSame]),
            "Recursive search did not find both same-named files.");
        Check(same.All(entry => entry.FullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)),
            "Search returned an entry outside the indexed root.");
        Check(snapshot.Search(root, "outside", showHidden: true).Count == 0,
            "Search read a sibling folder with a similar prefix.");
        List<FileEntry> scoped = snapshot.Search(left, "same", showHidden: false);
        Check(scoped.Count == 1 && scoped[0].FullPath == leftSame, "Search leaked outside its current directory.");
        Check(snapshot.Search(left, "deep", showHidden: true).Count == 0, "A descendant of another branch was found.");

        Check(snapshot.Search(root, "secret", showHidden: false).Count == 0,
            "A file below a dot-prefixed folder was shown with hidden files disabled.");
        Check(snapshot.Search(root, "secret", showHidden: true).Count == 1,
            "Hidden search did not find the file below the hidden folder.");
        Check(snapshot.Search(hiddenFolder, "secret", showHidden: false).Count == 1,
            "The search root itself was treated as a hidden condition.");
        Check(snapshot.Search(root, "hidden", showHidden: false).Count == 0 &&
            snapshot.Search(root, "hidden", showHidden: true).Count == 2,
            "Hidden and system entries were not filtered by the index search.");

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await CheckCancelled(() => service.BuildAsync(root, null, cancelled.Token));
        }

        // A synthetic tree exercises unreadable folders, reparse points and cancellation.
        const string fakeRoot = @"C:\index-test-root";
        string fakeGood = Path.Combine(fakeRoot, "good");
        string fakeDenied = Path.Combine(fakeRoot, "denied");
        string fakeLink = Path.Combine(fakeRoot, "link");
        DateTimeOffset stamp = new(2024, 5, 1, 12, 0, 0, TimeSpan.Zero);
        int linkReads = 0;
        int calls = 0;
        var fake = new DirectoryIndexService((path, token) =>
        {
            calls++;
            if (string.Equals(path, fakeRoot, StringComparison.OrdinalIgnoreCase))
                return
                [
                    new FileEntry("ok.txt", Path.Combine(fakeRoot, "ok.txt"), false, 10, stamp, FileAttributes.Normal),
                    new FileEntry("good", fakeGood, true, 0, stamp, FileAttributes.Directory),
                    new FileEntry("denied", fakeDenied, true, 0, stamp, FileAttributes.Directory),
                    new FileEntry("link", fakeLink, true, 0, stamp, FileAttributes.Directory | FileAttributes.ReparsePoint)
                ];
            if (string.Equals(path, fakeGood, StringComparison.OrdinalIgnoreCase))
                return [new FileEntry("good.txt", Path.Combine(fakeGood, "good.txt"), false, 20, stamp, FileAttributes.Normal)];
            if (string.Equals(path, fakeDenied, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("denied");
            if (string.Equals(path, fakeLink, StringComparison.OrdinalIgnoreCase))
            {
                linkReads++;
                return [];
            }
            throw new DirectoryNotFoundException(path);
        });
        DirectoryIndexSnapshot partial = await fake.BuildAsync(fakeRoot);
        Check(partial.IsComplete == false && partial.InaccessibleDirectoryCount == 1,
            "An unreadable child folder did not make the totals incomplete.");
        Check(partial.GetTotalSize(fakeGood) == 20, "A readable child folder lost its total.");
        Check(partial.GetTotalSize(fakeDenied) is null && partial.GetTotalSize(fakeRoot) is null,
            "An incomplete folder reported an exact total.");
        Check(partial.GetTotalSize(fakeLink) is null && linkReads == 0,
            "A reparse-point folder was followed or reported a total.");
        Check(partial.IsIndexedFolder(fakeRoot) && partial.IsIndexedFolder(fakeGood) &&
            !partial.IsIndexedFolder(fakeDenied) && !partial.IsIndexedFolder(fakeLink),
            "A failed child folder was reported as an indexed folder with searchable coverage.");

        using var duringBuild = new CancellationTokenSource();
        int cancellationCalls = 0;
        var cancelling = new DirectoryIndexService((path, token) =>
        {
            cancellationCalls++;
            duringBuild.Cancel();
            token.ThrowIfCancellationRequested();
            return [];
        });
        await CheckCancelled(() => cancelling.BuildAsync(fakeRoot, null, duringBuild.Token));
        Check(cancellationCalls >= 1, "The cancelling reader was never called.");
    }

    private static async Task TestDirectoryIndexCache(string sandbox)
    {
        string root = CreateCaseDirectory(sandbox, "index-cache");
        await File.WriteAllBytesAsync(Path.Combine(root, "one.txt"), new byte[3]);
        string child = Path.Combine(root, "child");
        Directory.CreateDirectory(child);
        await File.WriteAllBytesAsync(Path.Combine(child, "two.txt"), new byte[4]);
        var service = new DirectoryIndexService();
        DirectoryIndexSnapshot snapshot = await service.BuildAsync(root);

        int builds = 0;
        int snapshotsPublished = 0;
        var cache = new DirectoryIndexCache(action => action(),
            async (path, progress, token) =>
            {
                Interlocked.Increment(ref builds);
                return await service.BuildAsync(path, progress, token);
            }) { };
        cache.SnapshotsChanged += () => snapshotsPublished++;
        try
        {
            Check(builds == 0 && cache.FindFor(root) is null && cache.GetFolderSize(child) is null,
                "The index was built or queried before the user requested it.");
            cache.Toggle(root, null);
            bool ready = await WaitForAsync(() => !cache.IsRunning && cache.FindFor(root) is not null,
                TimeSpan.FromSeconds(20));
            Check(ready, "The requested index was never published.");
            Check(builds == 1, $"The index builder ran {builds} times for one request.");
            Check(cache.GetFolderSize(root) == 7 && cache.GetFolderSize(child) == 4,
                "Published folder totals did not match the tree.");
            Check(cache.LastResult is { Outcome: DirectoryIndexOutcome.Completed, MissingCount: 0, PointInTime: false },
                "A successful index did not report completion.");
            Check(cache.IsPointInTime(root) == false, "A watched index was reported as point-in-time.");
            DirectoryIndexSnapshot firstPublished = cache.FindFor(root)!;

            // A change keeps the finished snapshot searchable and marks the root stale.
            await File.WriteAllBytesAsync(Path.Combine(child, "three.txt"), new byte[5]);
            bool stale = await WaitForAsync(() => cache.IsStaleFor(root), TimeSpan.FromSeconds(15));
            Check(stale && ReferenceEquals(cache.FindFor(root), firstPublished) &&
                cache.GetFolderSize(root) == 7 && cache.GetFolderSize(child) == 4,
                "A changed indexed folder lost its finished snapshot, totals or stale marker.");
            Check(cache.GetFolderSize(root) == 7 && builds == 1 && snapshotsPublished == 1,
                "Watching a change replaced the snapshot or started an automatic rebuild.");

            // Further watcher events for the same generation must not re-publish or remove it.
            await File.WriteAllBytesAsync(Path.Combine(child, "four.txt"), new byte[2]);
            await Task.Delay(350);
            Check(cache.IsStaleFor(child) && ReferenceEquals(cache.FindFor(root), firstPublished) &&
                builds == 1 && snapshotsPublished == 1,
                "Repeated watcher events republished or dropped the stale snapshot.");

            // A successful manual re-index replaces the snapshot and clears the stale state.
            // The fixture changes files immediately before this rebuild; disable only the
            // new job's watcher so a delayed directory timestamp cannot cancel the test.
            DirectoryIndexCache.WatcherDisabledForTests = true;
            bool rebuilt;
            try
            {
                cache.Toggle(root, null);
                rebuilt = await WaitForAsync(() => !cache.IsRunning && !cache.IsStaleFor(root) &&
                    cache.GetFolderSize(root) == 14, TimeSpan.FromSeconds(20));
            }
            finally
            {
                DirectoryIndexCache.WatcherDisabledForTests = false;
            }
            Check(rebuilt && builds == 2 && snapshotsPublished == 2 &&
                cache.FindFor(root) is { } refreshed && !ReferenceEquals(refreshed, firstPublished) &&
                refreshed.Search(child, "four", showHidden: false).Any(),
                $"A successful re-index did not publish the new snapshot or clear the stale state: rebuilt={rebuilt}, " +
                $"builds={builds}, published={snapshotsPublished}, running={cache.IsRunning}, stale={cache.IsStaleFor(root)}, " +
                $"size={cache.GetFolderSize(root)}, result={cache.LastResult}");
        }
        finally
        {
            cache.Dispose();
        }

        // A snapshot from a location that cannot be watched is point-in-time
        // and is dropped by a manual refresh.
        DirectoryIndexCache.WatcherDisabledForTests = true;
        try
        {
            var pointInTimeCache = new DirectoryIndexCache(action => action(),
                async (path, progress, token) => await service.BuildAsync(path, progress, token));
            int pointInTimePublished = 0;
            pointInTimeCache.SnapshotsChanged += () => pointInTimePublished++;
            try
            {
                pointInTimeCache.Toggle(root, null);
                bool ready = await WaitForAsync(() => !pointInTimeCache.IsRunning &&
                    pointInTimeCache.FindFor(root) is not null, TimeSpan.FromSeconds(20));
                Check(ready && pointInTimeCache.IsPointInTime(root),
                    "A location without a watcher was not reported as point-in-time.");
                DirectoryIndexSnapshot retained = pointInTimeCache.FindFor(root)!;
                pointInTimeCache.MarkPointInTimeStale(child);
                Check(pointInTimeCache.IsStaleFor(root) && pointInTimeCache.IsStaleFor(child) &&
                    ReferenceEquals(pointInTimeCache.FindFor(root), retained) &&
                    pointInTimeCache.GetFolderSize(child) == 11 && pointInTimeCache.LastResult?.Outcome == DirectoryIndexOutcome.Completed &&
                    pointInTimePublished == 1,
                    "A manual refresh dropped or replaced the point-in-time snapshot instead of marking it stale.");
            }
            finally
            {
                pointInTimeCache.Dispose();
            }
        }
        finally
        {
            DirectoryIndexCache.WatcherDisabledForTests = false;
        }

        // Cancellation posted after a successful build must not replace the old snapshot.
        var queued = new Queue<Action>();
        string raceRoot = CreateCaseDirectory(sandbox, "index-race");
        await File.WriteAllBytesAsync(Path.Combine(raceRoot, "one.txt"), new byte[3]);
        var raceSnapshot = await service.BuildAsync(raceRoot);
        int raceBuilds = 0;
        var raceCache = new DirectoryIndexCache(action => queued.Enqueue(action), (path, progress, token) =>
        {
            raceBuilds++;
            return Task.FromResult(raceSnapshot);
        });
        try
        {
            raceCache.Toggle(raceRoot, null);
            Check(await WaitForAsync(() => queued.Count > 0 && raceBuilds == 1, TimeSpan.FromSeconds(10)),
                "The racing build did not post its commit.");
            raceCache.Toggle(raceRoot, null);
            while (queued.Count > 0) queued.Dequeue()();
            Check(raceCache.FindFor(raceRoot) is null &&
                raceCache.LastResult?.Outcome == DirectoryIndexOutcome.Cancelled,
                "A commit queued before cancellation was published.");
        }
        finally
        {
            raceCache.Dispose();
        }

        // Cancellation during the reverse aggregation must abort the build.
        using var aggregateCancel = new CancellationTokenSource();
        int aggregateCalls = 0;
        int aggregateFiles = 0;
        var aggregateService = new DirectoryIndexService((path, token) =>
        {
            aggregateCalls++;
            if (aggregateCalls > 6) aggregateCancel.Cancel();
            return
            [
                new FileEntry("child", Path.Combine(path, "child"), true, 0, default, FileAttributes.Directory),
                new FileEntry($"f{aggregateFiles++}.bin", Path.Combine(path, $"f{aggregateFiles}.bin"), false, 1, default, FileAttributes.Normal)
            ];
        });
        await CheckCancelled(() => aggregateService.BuildAsync(@"C:\index-aggregate-root", null, aggregateCancel.Token));

        // Cancelling a reindex keeps the previous published snapshot.
        int slowBuilds = 0;
        var cancelCache = new DirectoryIndexCache(action => action(), async (path, progress, token) =>
        {
            if (Interlocked.Increment(ref slowBuilds) == 1) return snapshot;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return snapshot;
        });
        try
        {
            cancelCache.Toggle(root, null);
            Check(await WaitForAsync(() => !cancelCache.IsRunning && cancelCache.FindFor(root) is not null,
                TimeSpan.FromSeconds(20)), "The first index was not published.");
            cancelCache.MarkPathsChanged([Path.Combine(root, "one.txt")]);
            Check(cancelCache.IsStaleFor(root) && cancelCache.FindFor(root) is not null &&
                cancelCache.GetFolderSize(root) == 7,
                "Marking a path stale lost the existing snapshot or totals.");
            cancelCache.Toggle(root, null);
            Check(await WaitForAsync(() => slowBuilds == 2 && cancelCache.IsRunning, TimeSpan.FromSeconds(10)),
                "The reindex did not start.");
            cancelCache.Toggle(root, null);
            Check(await WaitForAsync(() => !cancelCache.IsRunning &&
                cancelCache.LastResult?.Outcome == DirectoryIndexOutcome.Cancelled, TimeSpan.FromSeconds(20)),
                "Cancelling the reindex did not settle.");
            Check(cancelCache.FindFor(root) is not null && cancelCache.IsStaleFor(root) &&
                cancelCache.GetFolderSize(root) == 7,
                "Cancelling a reindex discarded the previous snapshot or cleared its stale state.");
        }
        finally
        {
            cancelCache.Dispose();
        }

        // A failed reindex keeps the stale snapshot available for searching.
        int failureBuilds = 0;
        var failureCache = new DirectoryIndexCache(action => action(), async (path, progress, token) =>
        {
            if (Interlocked.Increment(ref failureBuilds) == 1)
                return await service.BuildAsync(path, progress, token);
            throw new IOException("simulated index failure");
        });
        try
        {
            failureCache.Toggle(root, null);
            Check(await WaitForAsync(() => !failureCache.IsRunning && failureCache.FindFor(root) is not null,
                TimeSpan.FromSeconds(20)), "The failure-test index was not published.");
            failureCache.MarkPathsChanged([Path.Combine(root, "one.txt")]);
            failureCache.Toggle(root, null);
            Check(await WaitForAsync(() => !failureCache.IsRunning &&
                failureCache.LastResult?.Outcome == DirectoryIndexOutcome.Failed, TimeSpan.FromSeconds(20)),
                "The failing reindex did not settle as failed.");
            Check(failureCache.FindFor(root) is not null && failureCache.IsStaleFor(root) &&
                failureCache.GetFolderSize(child) == 11,
                "A failed reindex discarded the previous stale snapshot.");
        }
        finally
        {
            failureCache.Dispose();
        }

        // A change observed during a manual rebuild leaves the previous snapshot stale.
        int changingBuilds = 0;
        var changingGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changingCache = new DirectoryIndexCache(action => action(), async (path, progress, token) =>
        {
            if (Interlocked.Increment(ref changingBuilds) == 1)
                return await service.BuildAsync(path, progress, token);
            await changingGate.Task;
            return await service.BuildAsync(path, progress, token);
        });
        try
        {
            changingCache.Toggle(root, null);
            Check(await WaitForAsync(() => !changingCache.IsRunning && changingCache.FindFor(root) is not null,
                TimeSpan.FromSeconds(20)), "The changing-build index was not published.");
            DirectoryIndexSnapshot beforeChange = changingCache.FindFor(root)!;
            changingCache.Toggle(root, null);
            Check(await WaitForAsync(() => changingBuilds == 2 && changingCache.IsRunning, TimeSpan.FromSeconds(10)),
                "The changing-build reindex did not start.");
            changingCache.MarkPathsChanged([Path.Combine(root, "one.txt")]);
            changingGate.SetResult();
            Check(await WaitForAsync(() => !changingCache.IsRunning &&
                changingCache.LastResult?.Outcome == DirectoryIndexOutcome.Changed, TimeSpan.FromSeconds(20)),
                "A change during the rebuild did not cancel its publication.");
            Check(ReferenceEquals(changingCache.FindFor(root), beforeChange) && changingCache.IsStaleFor(root) &&
                changingCache.GetFolderSize(root) == 14,
                "A change during rebuild replaced or dropped the previous snapshot.");
        }
        finally
        {
            changingGate.TrySetResult();
            changingCache.Dispose();
        }

        // Only three roots are kept, most recent first.
        var roots = new List<string>();
        for (int index = 0; index < 4; index++)
        {
            string folder = CreateCaseDirectory(sandbox, $"index-mru-{index}");
            await File.WriteAllBytesAsync(Path.Combine(folder, "file.txt"), new byte[3 + index]);
            roots.Add(folder);
        }
        var mruCache = new DirectoryIndexCache(action => action(), async (path, progress, token) =>
            await service.BuildAsync(path, progress, token));
        try
        {
            foreach (string folder in roots.Take(3))
            {
                mruCache.Toggle(folder, null);
                Check(await WaitForAsync(() => !mruCache.IsRunning && mruCache.FindFor(folder) is not null,
                    TimeSpan.FromSeconds(20)), $"The index for {folder} was not published.");
            }
            Check(mruCache.FindForUse(roots[0]) is not null, "Recent use did not find the existing root.");
            // Passive status and size lookups must not reorder the cache.
            _ = mruCache.FindFor(roots[1]);
            _ = mruCache.GetFolderSize(roots[2]);
            mruCache.Toggle(roots[3], null);
            Check(await WaitForAsync(() => !mruCache.IsRunning && mruCache.FindFor(roots[3]) is not null,
                TimeSpan.FromSeconds(20)), "The fourth index was not published.");
            Check(mruCache.FindFor(roots[1]) is null,
                "The least recently used root was not evicted.");
            Check(mruCache.FindFor(roots[0]) is not null && mruCache.FindFor(roots[2]) is not null,
                "Passive lookups or a wrong policy evicted a recently used root.");
        }
        finally
        {
            mruCache.Dispose();
        }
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

                        // The six column headers are clickable; media columns collect the
                        // metadata for every shown file before replacing the list once.
                        tab.SelectAll();
                        Dispatcher.UIThread.RunJobs();
                        var resolutionHeader = tab.Preview.FindControl<Button>("ResolutionHeader");
                        var durationHeader = tab.Preview.FindControl<Button>("DurationHeader");
                        var nameHeader = tab.Preview.FindControl<Button>("NameHeader");
                        Check(resolutionHeader is not null && durationHeader is not null && nameHeader is not null,
                            "A media column header was not found.");
                        resolutionHeader!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        bool resolutionSorted = await WaitForAsync(() => tab.SortColumn == 4 && !tab.SortDescending &&
                            tab.ItemCount == names.Length && resolutionHeader.Content is string arrow && arrow.EndsWith('▲'),
                            TimeSpan.FromSeconds(20));
                        Check(resolutionSorted, "Clicking the resolution header did not sort by resolution.");
                        Check(DisplayedPreviews(tab).First().Name == imageName,
                            "The only file with a known resolution was not first in ascending resolution order.");
                        Check(resolutionHeader.Content is string ascendingResolution && ascendingResolution.EndsWith('▲'),
                            "The resolution header did not show an ascending arrow.");
                        Check(tab.SelectedCount == names.Length, "Sorting by resolution lost the selection.");

                        resolutionHeader.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        bool resolutionDescending = await WaitForAsync(() => tab.SortColumn == 4 && tab.SortDescending &&
                            tab.ItemCount == names.Length && resolutionHeader.Content is string arrow && arrow.EndsWith('▼'),
                            TimeSpan.FromSeconds(20));
                        Check(resolutionDescending, "Clicking the resolution header again did not reverse the order.");
                        Check(resolutionHeader.Content is string descendingResolution && descendingResolution.EndsWith('▼'),
                            "The resolution header did not show a descending arrow.");
                        Check(DisplayedPreviews(tab).First().Name == imageName,
                            "Unknown resolutions moved before the known resolution in descending order.");

                        durationHeader!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        bool durationSorted = await WaitForAsync(() => tab.SortColumn == 5 && !tab.SortDescending &&
                            tab.ItemCount == names.Length && durationHeader.Content is string arrow && arrow.EndsWith('▲'),
                            TimeSpan.FromSeconds(20));
                        Check(durationSorted, "Clicking the duration header did not sort by duration.");
                        Check(durationHeader.Content is string ascendingDuration && ascendingDuration.EndsWith('▲'),
                            "The duration header did not show an ascending arrow.");

                        nameHeader!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        bool nameSorted = await WaitForAsync(() => tab.SortColumn == 0 && !tab.SortDescending &&
                            tab.ItemCount == names.Length && nameHeader.Content is string arrow && arrow.EndsWith('▲'),
                            TimeSpan.FromSeconds(20));
                        Check(nameSorted, "Clicking the name header did not restore the name order.");
                        Check(tab.SelectedCount == names.Length, "Returning to the name column lost the selection.");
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
                        Check(imageTile.DetailText == imageTile.SizeText &&
                            !imageTile.DetailText.Contains("128 × 64", StringComparison.Ordinal),
                            "The image tile should show its size without its resolution.");

                        using (var detailCache = new PreviewImageCache(1))
                        {
                            var mediaEntry = new FileEntry("sample.txt", @"C:\sample.txt", false, 2048,
                                DateTimeOffset.UnixEpoch, FileAttributes.Normal);
                            var mediaPreview = new EntryPreview(mediaEntry, detailCache);
                            mediaPreview.ApplyMetadata(new MediaMetadata(1920, 1080, TimeSpan.FromSeconds(65)));
                            Check(mediaPreview.DetailText == $"01:05 · {Formatting.Size(2048)}",
                                "The media tile did not show duration followed by file size.");

                            var plainPreview = new EntryPreview(mediaEntry with { Name = "plain.txt" }, detailCache);
                            Check(plainPreview.DetailText == Formatting.Size(2048),
                                "The ordinary file tile did not show its size.");
                            var folderEntry = new FileEntry("folder", @"C:\folder", true, 0,
                                DateTimeOffset.UnixEpoch, FileAttributes.Directory);
                            var folderPreview = new EntryPreview(folderEntry, detailCache, folderSize: 5);
                            Check(folderPreview.DetailText == Formatting.Size(5),
                                "The indexed folder tile did not show its size.");
                            Check(!new EntryPreview(folderEntry, detailCache).HasDetail,
                                "A folder with an unknown size should not show a misleading value.");
                        }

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

                        // An explicit index turns the active search recursive, while plain
                        // navigation, filtering and reloading never start one.
                        string indexRoot = CreateCaseDirectory(sandbox, "index-ui");
                        string indexChild = Path.Combine(indexRoot, "하위");
                        Directory.CreateDirectory(indexChild);
                        await File.WriteAllBytesAsync(Path.Combine(indexRoot, "root.txt"), new byte[1]);
                        await File.WriteAllBytesAsync(Path.Combine(indexChild, "child.txt"), new byte[5]);
                        var indexService = new DirectoryIndexService();
                        int indexBuilds = 0;
                        DirectoryIndexCache.WatcherDisabledForTests = true;
                        var indexCache = new DirectoryIndexCache(action => Dispatcher.UIThread.Post(action),
                            async (path, progress, token) =>
                            {
                                Interlocked.Increment(ref indexBuilds);
                                return await indexService.BuildAsync(path, progress, token);
                            });
                        ExplorerTab? indexTab = null;
                        Window? indexWindow = null;
                        try
                        {
                            indexTab = new ExplorerTab(false, action => Dispatcher.UIThread.Post(action), 1, indexCache);
                            indexWindow = new Window
                            {
                                Width = 720,
                                Height = 460,
                                ShowInTaskbar = false,
                                Content = indexTab.Preview
                            };
                            indexWindow.Show();
                            await indexTab.NavigateAsync(indexRoot);
                            Dispatcher.UIThread.RunJobs();
                            Check(indexBuilds == 0, "Normal navigation started an index.");
                            int locationChanges = 0;
                            indexTab.LocationChanged += (_, _) => locationChanges++;
                            await indexTab.ReloadAsync();
                            Dispatcher.UIThread.RunJobs();
                            Check(indexBuilds == 0, "A manual reload started an index.");
                            Check(locationChanges == 0, "Reloading a folder reported a location change.");
                            await indexTab.SetFilterAsync("child");
                            Dispatcher.UIThread.RunJobs();
                            Check(indexTab.ItemCount == 0, "A direct search unexpectedly found a descendant before indexing.");
                            Check(indexBuilds == 0, "A direct search started an index.");
                            Check(locationChanges == 0, "Filtering a folder reported a location change.");
                            await indexTab.NavigateAsync(Path.Combine(indexRoot, "missing-folder"));
                            Dispatcher.UIThread.RunJobs();
                            Check(indexTab.Error is not null && locationChanges == 0,
                                "A failed navigation reported a location change.");
                            await indexTab.ReloadAsync();
                            Dispatcher.UIThread.RunJobs();
                            Check(indexTab.Error is null, "Reloading did not recover from the failed navigation.");

                            await Task.Delay(300);
                            indexCache.Toggle(indexRoot, indexTab);
                            bool uiIndexReady = await WaitForAsync(() => !indexCache.IsRunning &&
                                indexCache.FindFor(indexRoot) is not null, TimeSpan.FromSeconds(20));
                            Check(uiIndexReady, "The UI index was not published: " +
                                $"running={indexCache.IsRunning}, root={indexCache.FindFor(indexRoot)?.Root}, result={indexCache.LastResult}");
                            Check(await WaitForAsync(() => indexTab.ItemCount == 1 &&
                                indexTab.Preview.AllEntries.Any(preview => preview.Entry.Name == "child.txt"),
                                TimeSpan.FromSeconds(10)), "A finished index was not applied to the active search.");
                            Check(indexBuilds == 1, $"The index builder ran {indexBuilds} times instead of once.");

                            // The index stays searchable when the tree changes; selection and
                            // filter survive watcher refreshes and F5 until the user re-indexes.
                            indexTab.SelectAll();
                            Dispatcher.UIThread.RunJobs();
                            Check(indexTab.SelectedCount == 1, "The recursive result could not be selected.");
                            string newChildPath = Path.Combine(indexChild, "new-child.txt");
                            await File.WriteAllBytesAsync(newChildPath, new byte[7]);
                            indexCache.MarkPathsChanged([newChildPath]);
                            Check(await WaitForAsync(() => indexCache.IsStaleFor(indexRoot), TimeSpan.FromSeconds(15)),
                                "A change below the indexed folder did not mark the index stale.");
                            await Task.Delay(650);
                            Dispatcher.UIThread.RunJobs();
                            Check(indexTab.Filter == "child" && indexTab.ItemCount == 1 && indexTab.SelectedCount == 1 &&
                                indexTab.Preview.AllEntries.Single().Entry.Name == "child.txt",
                                "A changed index dropped search results, filter or selection before re-indexing.");
                            await indexTab.RefreshAsync();
                            Dispatcher.UIThread.RunJobs();
                            Check(indexTab.Filter == "child" && indexTab.ItemCount == 1 && indexTab.SelectedCount == 1 &&
                                indexCache.FindFor(indexRoot) is not null && indexCache.IsStaleFor(indexRoot),
                                "F5 cleared the stale search result, filter or selection.");

                            string indexedChildFile = Path.Combine(indexChild, "child.txt");
                            Check(indexCache.ExcludeIndexPath(indexChild, true) &&
                                await WaitForAsync(() => indexTab.ItemCount == 0, TimeSpan.FromSeconds(10)),
                                "A confirmed-gone folder was not hidden from stale search results.");
                            Check(indexCache.UnexcludeIndexPath(indexChild, true) &&
                                await WaitForAsync(() => indexTab.ItemCount == 1, TimeSpan.FromSeconds(10)),
                                "Restoring the folder did not bring its indexed result back.");
                            Check(indexCache.ExcludeIndexPath(indexedChildFile, false) &&
                                await WaitForAsync(() => indexTab.ItemCount == 0, TimeSpan.FromSeconds(10)),
                                "A confirmed-gone file was not hidden from stale search results.");
                            Check(indexCache.UnexcludeIndexPath(indexedChildFile, false) &&
                                await WaitForAsync(() => indexTab.ItemCount == 1, TimeSpan.FromSeconds(10)),
                                "Restoring the file did not bring its indexed result back.");

                            indexCache.Toggle(indexRoot, indexTab);
                            Check(await WaitForAsync(() => !indexCache.IsRunning && !indexCache.IsStaleFor(indexRoot) &&
                                indexTab.ItemCount == 2 &&
                                indexTab.Preview.AllEntries.Any(preview => preview.Entry.Name == "new-child.txt"),
                                TimeSpan.FromSeconds(20)),
                                "Re-indexing did not add the new file, clear the stale state and reapply the search.");
                            Check(indexBuilds == 2, $"The UI re-index ran {indexBuilds} times instead of twice.");

                            await indexTab.SetFilterAsync(string.Empty);
                            Dispatcher.UIThread.RunJobs();
                            Check(indexTab.ItemCount == 2, "Clearing the search did not return the direct listing.");
                            EntryPreview folderPreview = indexTab.Preview.AllEntries.Single(preview => preview.Entry.IsDirectory);
                            Check(folderPreview.SizeText == Formatting.Size(12),
                                $"The indexed folder showed '{folderPreview.SizeText}' instead of 12 B.");
                            Check(folderPreview.DetailText.Contains(Formatting.Size(12), StringComparison.Ordinal),
                                "The tile detail did not include the folder total.");
                            Check(indexCache.GetFolderSize(indexRoot) == 13,
                                "The current folder total was not available.");
                            Check(indexBuilds == 2, "Browsing an indexed folder started another build.");
                        }
                        finally
                        {
                            DirectoryIndexCache.WatcherDisabledForTests = false;
                            indexCache.Dispose();
                            try { indexWindow?.Close(); } catch (Exception) { }
                            indexTab?.Dispose();
                            Dispatcher.UIThread.RunJobs();
                        }

                        // Generated shell commands are a MenuItem subclass. Without the base
                        // style key the Fluent theme supplies no template, which is the
                        // reported empty line in "더 보기".
                        var favoriteItem = new ShellContextMenu.FavoriteMenuItem("속성");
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
                        await TestWindowsExplorerLauncherAsync();
                        TestContextMenuFavorites();
                        ShellMenuBehaviorTests.Run();
                        ClipboardMenuTests.Run();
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
                        Check(starredWindow.RecentItems.Contains(favoriteDirectory, StringComparer.OrdinalIgnoreCase),
                            "The opened folder was not in the in-memory recent list.");
                        Check(starredWindow.SidebarSectionOrder().SequenceEqual(
                                new[] { "즐겨찾기", "최근", "빠른 접근", "드라이브" }),
                            "The sidebar sections are not in the requested order.");
                        var sidebar = starredWindow.FindControl<StackPanel>("Sidebar");
                        var recentToggle = sidebar?.Children.OfType<Avalonia.Controls.Button>().FirstOrDefault(button =>
                            Avalonia.Automation.AutomationProperties.GetName(button) == "최근");
                        Check(recentToggle is not null, "The recent section toggle was not found.");
                        recentToggle!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Check(!starredWindow.RecentExpanded && !starredWindow.RecentListVisible,
                            "The recent section did not collapse.");
                        recentToggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Check(starredWindow.RecentExpanded && starredWindow.RecentListVisible,
                            "The recent section did not expand again.");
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
                        Check(restoredWindow.RecentItems.Count == 1 &&
                            restoredWindow.RecentItems[0] == ExplorerTab.NormalizePath(favoriteDirectory),
                            "The window-scoped recent list was persisted or shared with another window.");
                        await PathAndClickTests.RunClickBehaviorTests(sandbox);
                        await RecycleViewTests.RunAsync(sandbox);
                        await AdministratorLaunchTests.RunSettingsGeneralTest(sandbox);
                        await DebugLogTests.RunSettingsUiAsync(sandbox);
                        await DebugLogTests.RunPreviewCancellationUiAsync(sandbox);
                        await ShellDiagnosticsTests.RunUiAsync(restoredWindow, sandbox);
                        FavoriteSettingsTests.Run(sandbox);
                        await ListingPerformanceTests.RunUiTests(sandbox);
                        await PathAndClickTests.RunViewIntegrationTests(sandbox);
                        await SplitViewTests.RunSplitViewUiTests(sandbox);
                        await IndexRetentionTests.TestMainWindowSplitStaleButton(sandbox);
                        await ArchiveCheckUiTests.RunAsync(sandbox);
                        await VerificationUiTests.RunAsync(sandbox);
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

    /// <summary>Verifies the ShellExecuteEx launcher contract, STA execution and in-flight guard.</summary>
    private static async Task TestWindowsExplorerLauncherAsync()
    {
        string[] accepted =
        [
            @"C:\Users\Example\Documents",
            @"C:\Users\한글 사용자\日本語 폴더\🚀",
            @"C:\Temp\a, b & c (d)\folder",
            @"C:\",
            @"C:\folder with trailing\",
            @"\\server\share\",
            @"\\server\share\dir with space"
        ];
        foreach (string path in accepted)
            Check(WindowsExplorerLauncher.ValidateFolderPath(path) == path,
                $"A valid Explorer path changed before the COM call: {path}");

        foreach (string invalid in new[] { "relative\\folder", "C:\\bad\\\"quoted", "C:\\bad\\\nline", "C:\\bad\\\rline", "C:\\bad\\" + (char)0 + "quoted", "   ", "" })
        {
            bool rejected = false;
            try { _ = WindowsExplorerLauncher.ValidateFolderPath(invalid); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, $"An invalid Explorer path was accepted: {invalid}");
        }

        string expected = @"C:\Users\한글 사용자\日本語 폴더\🚀";
        WindowsExplorerLauncher.ShellExecuteInfo info = WindowsExplorerLauncher.CreateExecuteInfo(expected);
        Check(info.cbSize == (uint)Marshal.SizeOf<WindowsExplorerLauncher.ShellExecuteInfo>() && info.cbSize == 112,
            $"The SHELLEXECUTEINFOW size was {info.cbSize} instead of 112.");
        Check(info.fMask == (0x100u | 0x400u), "The ShellExecuteEx mask changed.");
        Check(info.lpVerb == "explore" && info.lpFile == expected && info.lpParameters is null &&
            info.lpDirectory is null && info.nShow == 1, "The ShellExecuteEx request changed the folder or verb.");
        Check(info.hwnd == IntPtr.Zero, "The ShellExecuteEx request passed an owner window.");

        string? captured = null;
        int calls = 0;
        ApartmentState apartment = ApartmentState.Unknown;
        await WindowsExplorerLauncher.OpenAsync(expected, path =>
        {
            captured = path;
            calls++;
            apartment = Thread.CurrentThread.GetApartmentState();
        });
        Check(calls == 1 && captured == expected, "The Shell launcher did not deliver the validated path exactly once.");
        Check(apartment == ApartmentState.STA, "The Shell explore call did not run on an STA thread.");
        Check(!WindowsExplorerLauncher.IsExecuting, "The launcher stayed busy after a successful request.");

        bool propagated = false;
        try
        {
            await WindowsExplorerLauncher.OpenAsync(expected, _ => throw new InvalidOperationException("shell failure"));
        }
        catch (InvalidOperationException error) when (error.Message == "shell failure")
        {
            propagated = true;
        }
        Check(propagated, "A Shell launcher worker failure was not propagated to the caller.");
        Check(!WindowsExplorerLauncher.IsExecuting, "The launcher stayed busy after a failed request.");

        bool rejectedBeforeThread = false;
        try { await WindowsExplorerLauncher.OpenAsync("relative\\folder", _ => { }); }
        catch (ArgumentException) { rejectedBeforeThread = true; }
        Check(rejectedBeforeThread, "An invalid path reached the Shell launcher worker.");

        // Timeout and single-in-flight behavior.
        using var gate = new ManualResetEventSlim(false);
        bool timedOut = false;
        try
        {
            await WindowsExplorerLauncher.OpenAsync(expected, _ => gate.Wait(TimeSpan.FromSeconds(5)),
                TimeSpan.FromMilliseconds(150));
        }
        catch (TimeoutException) { timedOut = true; }
        Check(timedOut, "A slow native launch did not time out.");
        Check(WindowsExplorerLauncher.IsExecuting, "A timed-out launch released the in-flight guard too early.");
        bool secondRejected = false;
        try { await WindowsExplorerLauncher.OpenAsync(expected, _ => { }, TimeSpan.FromSeconds(1)); }
        catch (InvalidOperationException) { secondRejected = true; }
        Check(secondRejected, "A second request started while the first was still in flight.");
        gate.Set();
        Check(await WaitForAsync(() => !WindowsExplorerLauncher.IsExecuting, TimeSpan.FromSeconds(10)),
            "The timed-out worker never finished.");
        int finished = 0;
        await WindowsExplorerLauncher.OpenAsync(expected, _ => finished++, TimeSpan.FromSeconds(2));
        Check(finished == 1 && !WindowsExplorerLauncher.IsExecuting,
            "The launcher did not accept a new request after the previous worker finished.");

        // Two sequential requests both run, and a COM initialization failure keeps its HRESULT.
        await WindowsExplorerLauncher.OpenAsync(expected, _ => finished++, TimeSpan.FromSeconds(2));
        Check(finished == 2 && !WindowsExplorerLauncher.IsExecuting, "A consecutive launcher request did not run.");
        int comHresult = unchecked((int)0x800401F0); // CO_E_NOTINITIALIZED
        bool comPropagated = false;
        try
        {
            await WindowsExplorerLauncher.OpenAsync(expected,
                _ => Marshal.ThrowExceptionForHR(comHresult), TimeSpan.FromSeconds(2));
        }
        catch (COMException error) when (error.HResult == comHresult)
        {
            comPropagated = true;
        }
        Check(comPropagated && !WindowsExplorerLauncher.IsExecuting,
            "A COM initialization failure lost its HRESULT or left the launcher busy.");
    }

    /// <summary>Verifies the star tree, toggles, synchronization and command separation without a shell.</summary>
    private static void TestContextMenuFavorites()
    {
        Check(ContextMenuFavorites.IdForLabel(ContextMenuFavorites.VerifyLabel) == ContextMenuFavorites.VerifyId &&
            ContextMenuFavorites.LabelForId(ContextMenuFavorites.VerifyId) == ContextMenuFavorites.VerifyLabel &&
            ContextMenuFavorites.IsBuiltIn(ContextMenuFavorites.VerifyId) &&
            ContextMenuFavorites.IsBuiltIn("label:/" + ContextMenuFavorites.ArchiveCheckLabel) &&
            ContextMenuFavorites.IsBuiltIn("label:/" + ContextMenuFavorites.VerifyFileLabel) &&
            ContextMenuFavorites.IsBuiltIn("label:/" + ContextMenuFavorites.VerifyFolderLabel),
            "The verification submenu and its children were not registered as fixed built-in menu items.");
        List<string> defaultOrder = ContextMenuFavorites.CompleteOrder(null, null);
        Check(defaultOrder.IndexOf("app:paste") < defaultOrder.IndexOf(ContextMenuFavorites.VerifyId) &&
            defaultOrder.IndexOf(ContextMenuFavorites.VerifyId) < defaultOrder.IndexOf("app:more") &&
            defaultOrder.IndexOf("app:more") < defaultOrder.IndexOf("app:original"),
            "The verification built-in was not placed after Paste and before the two menu gateways.");
        List<string> configuredOrder = ContextMenuFavorites.CompleteOrder(
            ["app:paste", "app:undo-move", "app:more", "app:original"], []);
        Check(configuredOrder.IndexOf("app:paste") < configuredOrder.IndexOf("app:undo-move") &&
            configuredOrder.IndexOf("app:undo-move") < configuredOrder.IndexOf(ContextMenuFavorites.VerifyId) &&
            configuredOrder.IndexOf(ContextMenuFavorites.VerifyId) < configuredOrder.IndexOf("app:more") &&
            configuredOrder.IndexOf("app:more") < configuredOrder.IndexOf("app:original"),
            "Adding the verification built-in disturbed saved menu positions or the terminal gateways.");
        ShellMenuEntry Leaf(string key, string text, uint command, bool enabled = true, bool check = false) =>
            new(key, text, command, enabled, check, Array.Empty<ShellMenuEntry>());

        var favorites = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "label:favorites", "verb:properties" };
        int saves = 0, commands = 0, originals = 0;
        var builder = new ShellContextMenu.ShellMenuBuilder(favorites, () => saves++,
            _ => commands++, () => originals++);
        var entries = new List<ShellMenuEntry>
        {
            Leaf("verb:open", "열기", 1),
            new("label:favorites", "즐겨찾기", 2, true, false,
                [Leaf("verb:properties", "속성", 9), Leaf("verb:disabled", "사용 안 함", 10, enabled: false)]),
            Leaf("verb:open", "열기 (중복)", 3),
            ShellMenuEntry.Separator,
            new("label:send", "보내기", null, true, false, [Leaf("label:send-to", "문서", 4)])
        };

        List<MenuItem> rootItems = builder.Build(entries);
        Check(rootItems.Count == 4, $"The root menu showed {rootItems.Count} items instead of favorites, '더 보기' and the original menu.");
        var rootFavorite = rootItems[0] as ShellContextMenu.FavoriteMenuItem;
        var rootProperties = rootItems[1] as ShellContextMenu.FavoriteMenuItem;
        Check(rootFavorite is { HasStar: false } &&
            string.Equals(rootFavorite.Header as string, "즐겨찾기", StringComparison.Ordinal),
            "A root favorite gained a star or lost its header.");
        Check(rootProperties is { HasStar: false } &&
            string.Equals(rootProperties.Header as string, "속성", StringComparison.Ordinal),
            "A nested root favorite gained a star or lost its header.");
        Check(rootItems[2] is MenuItem { Header: "더 보기" }, "The '더 보기' submenu was not before the original menu.");
        Check(rootItems[3] is MenuItem { Header: "Windows 원본 메뉴" } &&
            rootItems[3] is not ShellContextMenu.FavoriteMenuItem,
            "The original Windows menu was not the last root item without a favorite star.");

        var more = (MenuItem)rootItems[2];
        List<MenuItem> moreItems = more.Items.OfType<MenuItem>().ToList();
        Check(moreItems.Count == 4, $"The '더 보기' menu showed {moreItems.Count} shell items instead of 4.");
        Check(moreItems[0] is ShellContextMenu.FavoriteMenuItem { HasStar: true, IsStarred: false },
            "An unregistered command did not show an empty star.");
        Check(moreItems[1] is ShellContextMenu.FavoriteMenuItem { HasStar: true, IsStarred: true },
            "A registered command was not re-exposed with a filled star.");
        Check(moreItems[2] is ShellContextMenu.FavoriteMenuItem { HasStar: true, IsStarred: false },
            "A duplicate-key command lost its star or state.");
        Check(moreItems[3] is ShellContextMenu.FavoriteMenuItem { HasStar: true, IsStarred: false },
            "A submenu parent did not show a star.");
        var disabled = ((MenuItem)moreItems[1]).Items.OfType<MenuItem>()
            .OfType<ShellContextMenu.FavoriteMenuItem>().Single(item => (string)item.Header! == "사용 안 함");
        Check(disabled is { HasStar: true, ShellEnabled: false, IsEnabled: true },
            "A disabled shell command lost its interactive, unstarred state.");
        Check(more.Items.OfType<Separator>().Count() == 1 &&
            moreItems.All(item => !string.Equals(item.Header as string, "Windows 원본 메뉴", StringComparison.Ordinal)),
            "The original Windows menu should be outside '더 보기' with only the shell separator inside.");

        moreItems[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
        Check(commands == 1, "Clicking a like-any command did not invoke it exactly once.");
        builder.ToggleFavorite("verb:open");
        Check(saves == 1 && commands == 1 && favorites.Contains("verb:open"),
            "Toggling a star invoked the shell command or saved more than once.");
        Check(((ShellContextMenu.FavoriteMenuItem)moreItems[0]).IsStarred &&
            ((ShellContextMenu.FavoriteMenuItem)moreItems[2]).IsStarred,
            "Duplicate keys were not synchronized to the filled star.");
        builder.ToggleFavorite("verb:open");
        Check(saves == 2 && !favorites.Contains("verb:open") &&
            !((ShellContextMenu.FavoriteMenuItem)moreItems[0]).IsStarred &&
            !((ShellContextMenu.FavoriteMenuItem)moreItems[2]).IsStarred,
            "Unstarring did not clear every duplicate star.");

        disabled.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
        Check(commands == 1, "A disabled shell command was invoked from the menu.");
        builder.ToggleFavorite("verb:disabled");
        Check(saves == 3 && commands == 1 && favorites.Contains("verb:disabled") && disabled.IsStarred,
            "A disabled shell command could not be starred.");

        var rootOriginal = (MenuItem)rootItems[3];
        rootOriginal.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
        Check(originals == 1, "The original Windows menu action was not invoked exactly once from the root.");

        // An empty shell list still leaves the original menu at the root.
        List<MenuItem> emptyItems = builder.Build(Array.Empty<ShellMenuEntry>());
        Check(emptyItems.Count == 1 && emptyItems[0] is MenuItem { Header: "Windows 원본 메뉴" },
            "An empty shell menu did not keep only the original Windows menu.");

        // App-owned commands stay at the top while the original menu stays at the bottom.
        int appClicks = 0;
        var appHost = new MenuItem();
        var appCommands = new List<ShellContextAppCommand> { new("왼쪽 뷰에서 열기", () => appClicks++) };
        ShellContextMenu.FillLoaded(appHost.Items, appCommands, builder.Build(entries));
        Check(appHost.Items.Count == 7 && appHost.Items[0] is MenuItem { Header: "왼쪽 뷰에서 열기" } &&
            appHost.Items[1] is Separator &&
            appHost.Items[^1] is MenuItem { Header: "Windows 원본 메뉴" } &&
            appHost.Items[^1] is not ShellContextMenu.FavoriteMenuItem,
            "App commands, favorites and the root original menu were not ordered as expected.");
        ((MenuItem)appHost.Items[0]!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
        ((MenuItem)appHost.Items[^1]!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
        Check(appClicks == 1 && originals == 2,
            "App commands or the original root menu did not invoke their actions.");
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

    internal static void Check(bool condition, string message)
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
