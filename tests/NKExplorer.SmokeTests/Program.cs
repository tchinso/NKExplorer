using System.Collections;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using NKExplorer.Configuration;
using NKExplorer.Core;
using NKExplorer.Media;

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
                ("Windows Shell copy, move and rename", TestShellFileOperations),
                ("Windows Shell long-path copy capability", TestLongPathShellCopy),
                ("Unicode image metadata and thumbnails", TestImageMetadataAndThumbnails),
                ("Optional Windows audio and video samples", TestOptionalWindowsMediaSamples),
                ("Hidden virtual file list selection", TestVirtualListSelection)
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

    private static async Task TestVirtualListSelection(string sandbox)
    {
        string directory = CreateCaseDirectory(sandbox, "virtual-list");
        const string imageName = "한글-日本語-🐱.png";
        string[] names = ["한국어.txt", "日本語.txt", "🐱.txt", imageName];
        foreach (string name in names.Where(name => name != imageName))
            await File.WriteAllTextAsync(Path.Combine(directory, name), "fixture");
        CreateImageFixture(Path.Combine(directory, imageName));

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            Exception? failure = null;
            try
            {
                // No window is shown. The test owns these native handles and
                // pumps messages only in its own STA thread.
                using (var host = new Form { ShowInTaskbar = false })
                using (var tabs = new TabControl())
                {
                    Type tabType = typeof(DirectoryListingService).Assembly.GetType("NKExplorer.UI.ExplorerTab", throwOnError: true)!;
                    var tab = (TabPage)Activator.CreateInstance(tabType, [false])!;
                    host.Controls.Add(tabs);
                    tabs.TabPages.Add(tab);
                    _ = host.Handle;
                    _ = tabs.Handle;
                    _ = tab.Handle;
                    ListView list = tab.Controls.OfType<ListView>().Single();
                    _ = list.Handle;

                    host.BeginInvoke(new Action(async () =>
                    {
                        try
                        {
                            MethodInfo navigate = tabType.GetMethod("NavigateAsync")!;
                            await (Task)navigate.Invoke(tab, [directory])!;
                            string? error = (string?)tabType.GetProperty("Error")!.GetValue(tab);
                            Check(error is null, $"Navigation failed: {error}");
                            Check(list.VirtualMode && list.VirtualListSize == names.Length, "Virtual list was not populated.");

                            tabType.GetMethod("SelectAll")!.Invoke(tab, null);
                            var selected = (IReadOnlyList<FileEntry>)tabType.GetMethod("SelectedEntries")!.Invoke(tab, null)!;
                            Check(list.SelectedIndices.Count == names.Length && selected.Count == names.Length,
                                "SelectAll did not select every virtual item.");
                            Check(selected.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal).SetEquals(names),
                                "SelectedEntries did not match the displayed files.");

                            Check(list.View == View.Details, "List view should initially show details.");
                            int imageIndex = -1;
                            for (int index = 0; index < list.VirtualListSize; index++)
                                if (list.Items[index].Text == imageName) imageIndex = index;
                            Check(imageIndex >= 0, "The Unicode image was not shown in the list.");

                            ListViewItem? imageItem = null;
                            for (int attempt = 0; attempt < 150; attempt++)
                            {
                                imageItem = list.Items[imageIndex];
                                if (imageItem.SubItems[4].Text == "128 × 64" &&
                                    imageItem.ImageKey.Contains(imageName, StringComparison.Ordinal)) break;
                                await Task.Delay(40);
                            }
                            Check(imageItem is not null && imageItem.SubItems[4].Text == "128 × 64",
                                "The Unicode image resolution was not rendered in details view.");
                            Check(imageItem!.ImageKey.Contains(imageName, StringComparison.Ordinal) &&
                                list.SmallImageList!.Images.ContainsKey(imageItem.ImageKey),
                                "The image thumbnail was not attached to the virtual list item.");

                            MethodInfo setTile = tabType.GetMethod("SetTileView")!;
                            setTile.Invoke(tab, [true]);
                            Check(list.View == View.LargeIcon, "Tile mode did not switch the list to large icons.");
                            imageItem = list.Items[imageIndex];
                            Check(imageItem.Text.Contains(imageName, StringComparison.Ordinal) &&
                                imageItem.Text.Contains("128 × 64", StringComparison.Ordinal),
                                "Tile mode did not render the Unicode image name and resolution.");
                            setTile.Invoke(tab, [false]);
                            Check(list.View == View.Details && list.Items[imageIndex].SubItems[4].Text == "128 × 64",
                                "Switching back to details lost the rendered resolution.");
                        }
                        catch (Exception error)
                        {
                            failure = error;
                        }
                        finally
                        {
                            Application.ExitThread();
                        }
                    }));
                    Application.Run();
                }

                if (failure is null) completion.TrySetResult();
                else completion.TrySetException(failure);
            }
            catch (Exception error)
            {
                completion.TrySetException(error);
            }
        }) { IsBackground = true, Name = "NKExplorer isolated UI smoke test" };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();

        try
        {
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException)
        {
            backgroundTestMayBeRunning = true;
            throw;
        }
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
