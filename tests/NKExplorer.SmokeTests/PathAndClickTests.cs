using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NKExplorer.Configuration;
using NKExplorer.Core;
using NKExplorer.FileOperations;
using NKExplorer.Shell;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;
using Color = Avalonia.Media.Color;
using Button = Avalonia.Controls.Button;
using CheckBox = Avalonia.Controls.CheckBox;
using ComboBox = Avalonia.Controls.ComboBox;
using ListBox = Avalonia.Controls.ListBox;
using Point = Avalonia.Point;
using TabControl = Avalonia.Controls.TabControl;

namespace NKExplorer.SmokeTests;

/// <summary>Long-path policy, managed long-path file operations and click-decision tests.</summary>
internal static class PathAndClickTests
{
    internal static Task TestLongPathPolicyAndOperations(string sandbox)
    {
        // 259/260/261 boundary: reaching the legacy limit requires the setting.
        Check(!PathPolicy.IsLongPath(new string('a', 259)), "A 259-character path was treated as long.");
        Check(PathPolicy.IsLongPath(new string('a', 260)), "A 260-character path was not treated as long.");
        Check(PathPolicy.IsLongPath(new string('a', 261)), "A 261-character path was not treated as long.");

        string normal = PathPolicy.Normalize(@"\\?\C:\folder\sub\");
        Check(normal == @"C:\folder\sub", $"An extended drive path was not normalized: {normal}");
        string unc = PathPolicy.Normalize(@"\\?\UNC\server\share\dir");
        Check(unc == @"\\server\share\dir", $"An extended UNC path was not normalized: {unc}");
        Check(PathPolicy.Normalize(@"\\server\share\dir\") == @"\\server\share\dir", "A UNC path kept its trailing separator.");
        bool deviceRejected = false;
        try { PathPolicy.Normalize(@"\\.\C:\temp"); } catch (ArgumentException) { deviceRejected = true; }
        Check(deviceRejected, "A device-namespace path was accepted as a folder.");
        bool volumeRejected = false;
        try { PathPolicy.Normalize(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\"); } catch (ArgumentException) { volumeRejected = true; }
        Check(volumeRejected, "A volume GUID path was accepted as a folder.");
        Check(PathPolicy.ToExtendedPath(@"C:\a\b") == @"\\?\C:\a\b", "Drive extended-path conversion changed.");
        Check(PathPolicy.ToExtendedPath(@"\\server\share\a") == @"\\?\UNC\server\share\a", "UNC extended-path conversion changed.");
        Check(PathPolicy.ToExtendedPath(@"\\?\C:\a") == @"\\?\C:\a", "An already extended path was prefixed twice.");
        Check(PathPolicy.Parent(PathPolicy.Normalize(normal)) == @"C:\folder", "Parent of a normalized folder is wrong.");
        Check(PathPolicy.Parent(@"C:\") is null && PathPolicy.Parent(@"\\server\share") is null, "A root reported a parent.");
        Check(PathPolicy.SameVolume(@"C:\a", @"c:\b") && !PathPolicy.SameVolume(@"C:\a", @"D:\b") &&
            PathPolicy.SameVolume(@"\\server\share\a", @"\\SERVER\share\b") &&
            !PathPolicy.SameVolume(@"\\server\share\a", @"\\server\other\b"), "Volume comparison is wrong.");
        Check(PathPolicy.IsUnderOrEqual(@"C:\foo\bar", @"C:\foo") && !PathPolicy.IsUnderOrEqual(@"C:\foobar", @"C:\foo") &&
            PathPolicy.IsUnderOrEqual(@"C:\foo", @"C:\foo"), "Path containment confused name prefixes.");

        // Long Unicode and emoji folders: create, list, copy, collide, move and rename.
        string root = Path.Combine(sandbox, "long-path-한글-🐱");
        string deep = root;
        for (int level = 0; level < 6; level++)
            deep = Path.Combine(deep, $"단계-{level}-가나다라마바사-아자차카타파하-" + new string('x', 20));
        Check(deep.Length > 260, "The long-path fixture did not exceed 260 characters.");
        Check(LongPathFileOperations.CreateDirectory(deep), "Creating a long directory failed.");
        Check(!LongPathFileOperations.CreateDirectory(deep), "Creating an existing long directory reported success.");
        string filePath = Path.Combine(deep, "파일-日本語-🚀.txt");
        File.WriteAllText(PathPolicy.ToExtendedPath(filePath), "long contents");

        var listing = new DirectoryListingService();
        List<FileEntry> entries = listing.ListAsync(deep).GetAwaiter().GetResult();
        Check(entries.Count == 1 && entries[0].Name == "파일-日本語-🚀.txt", "A long Unicode directory was not listed.");
        Check(entries[0].FullPath == filePath && !entries[0].FullPath.StartsWith(@"\\?\", StringComparison.Ordinal),
            "Listed long paths were not ordinary drive paths.");

        string destination = Path.Combine(deep, "대상");
        Directory.CreateDirectory(PathPolicy.ToExtendedPath(destination));
        Check(LongPathFileOperations.CopyOrMove(new[] { filePath }, destination, move: false), "Long-path copy failed.");
        string copied = Path.Combine(destination, "파일-日本語-🚀.txt");
        Check(File.Exists(PathPolicy.ToExtendedPath(copied)) && File.Exists(PathPolicy.ToExtendedPath(filePath)),
            "Long-path copy did not keep the source or create the copy.");
        Check(LongPathFileOperations.CopyOrMove(new[] { filePath }, destination, move: false), "Second long-path copy failed.");
        Check(File.Exists(PathPolicy.ToExtendedPath(Path.Combine(destination, "파일-日本語-🚀 (1).txt"))),
            "A colliding long-path copy did not choose a unique name.");
        Check(File.ReadAllText(PathPolicy.ToExtendedPath(filePath)) == "long contents", "A colliding copy overwrote the source.");

        Check(LongPathFileOperations.Rename(copied, "이름바꾼-파일.txt"), "Long-path rename failed.");
        string renamed = Path.Combine(destination, "이름바꾼-파일.txt");
        Check(!File.Exists(PathPolicy.ToExtendedPath(copied)) && File.Exists(PathPolicy.ToExtendedPath(renamed)),
            "Long-path rename left the old name behind.");

        string moveTarget = Path.Combine(deep, "이동대상");
        Directory.CreateDirectory(PathPolicy.ToExtendedPath(moveTarget));
        Check(LongPathFileOperations.CopyOrMove(new[] { renamed }, moveTarget, move: true), "Long-path move failed.");
        Check(!File.Exists(PathPolicy.ToExtendedPath(renamed)) &&
            File.Exists(PathPolicy.ToExtendedPath(Path.Combine(moveTarget, "이름바꾼-파일.txt"))),
            "Same-volume long-path move did not move the file.");

        string folderSource = Path.Combine(deep, "복사할폴더");
        Directory.CreateDirectory(PathPolicy.ToExtendedPath(folderSource));
        File.WriteAllText(PathPolicy.ToExtendedPath(Path.Combine(folderSource, "안쪽.txt")), "deep");
        Check(LongPathFileOperations.CopyOrMove(new[] { folderSource }, destination, move: false), "Long folder copy failed.");
        Check(File.Exists(PathPolicy.ToExtendedPath(Path.Combine(destination, "복사할폴더", "안쪽.txt"))),
            "A recursive long-path folder copy lost a nested file.");

        bool selfCopyRejected = false;
        try { LongPathFileOperations.CopyOrMove(new[] { folderSource }, folderSource, move: false); }
        catch (IOException) { selfCopyRejected = true; }
        Check(selfCopyRejected, "Copying a long folder into itself was not rejected.");

        string existing = Path.Combine(destination, "기존.txt");
        string fresh = Path.Combine(destination, "새.txt");
        File.WriteAllText(PathPolicy.ToExtendedPath(existing), "a");
        File.WriteAllText(PathPolicy.ToExtendedPath(fresh), "b");
        bool overwriteRejected = false;
        try { LongPathFileOperations.Rename(fresh, "기존.txt"); }
        catch (IOException) { overwriteRejected = true; }
        Check(overwriteRejected && File.ReadAllText(PathPolicy.ToExtendedPath(existing)) == "a",
            "Long-path rename overwrote an existing file.");
        Check(File.ReadAllText(PathPolicy.ToExtendedPath(Path.Combine(destination, "복사할폴더", "안쪽.txt"))) == "deep",
            "Copying into the source folder damaged the source.");
        return Task.CompletedTask;
    }

    internal static async Task RunClickBehaviorTests(string sandbox)
    {
        string directory = Path.Combine(sandbox, "click-behaviour");
        Directory.CreateDirectory(directory);
        var cache = new PreviewImageCache(1);
        Window? window = null;
        ExplorerTab? policyTab = null;
        try
        {
            var entry = new FileEntry("file.txt", Path.Combine(directory, "file.txt"), false, 4, DateTimeOffset.Now, FileAttributes.Normal);
            var preview = new EntryPreview(entry, cache);
            var view = new ExplorerView();
            window = new Window { Width = 640, Height = 420, Content = view, ShowInTaskbar = false };
            window.Show();
            var other = new EntryPreview(new FileEntry("other.txt", Path.Combine(directory, "other.txt"), false,
                4, DateTimeOffset.Now, FileAttributes.Normal), cache);
            view.SetEntries(new[] { preview, other });
            Dispatcher.UIThread.RunJobs();

            foreach (bool tiles in new[] { false, true })
            {
                view.SetTileView(tiles);
                view.ResetSelection();
                view.ApplyClickSettings(false, false);
                Dispatcher.UIThread.RunJobs();
                string rowClass = tiles ? "tile" : "detailsRow";
                Check(await FindVisualAsync<Border>(view, border =>
                    border.Classes.Contains(rowClass) && ReferenceEquals(border.DataContext, other)) is not null,
                    "The rows needed for hover selection were not realized.");
                MovePointerOver(window, view, preview, tiles);
                Check(view.SelectedCount == 0, "Hover selected an item when single-click open was disabled.");

                view.ApplyClickSettings(true, false);
                MovePointerOver(window, view, preview, tiles);
                Check(view.SelectedPreviews.Count == 1 && ReferenceEquals(view.SelectedPreviews[0], preview),
                    "Hover did not select the item in single-click mode.");
                MovePointerOver(window, view, other, tiles, modifiers: KeyModifiers.Control);
                MovePointerOver(window, view, other, tiles, buttons: RawInputModifiers.LeftMouseButton);
                MovePointerOver(window, view, other, tiles, pointerType: PointerType.Touch);
                Check(view.SelectedPreviews.Count == 1 && ReferenceEquals(view.SelectedPreviews[0], preview),
                    "Hover changed selection during a modified, pressed, or touch gesture.");

                view.ScheduleOpenForTests(preview);
                MovePointerOver(window, view, other, tiles);
                Check(ReferenceEquals(view.SelectedPreviews[0], preview),
                    "Hover changed the target of a pending single-click open.");
                view.ApplyClickSettings(false, false);
                view.ApplyClickSettings(true, false);
                MovePointerOver(window, view, other, tiles);
                Check(view.SelectedPreviews.Count == 1 && ReferenceEquals(view.SelectedPreviews[0], other),
                    "Moving onto another item did not change the hovered selection.");
                view.SelectAll();
                MovePointerOver(window, view, preview, tiles);
                Check(view.SelectedCount == 2, "Hovering a selected item cleared a multi-selection.");
            }
            view.SetTileView(false);
            view.SetEntries(new[] { preview });
            Dispatcher.UIThread.RunJobs();

            int activations = 0, commands = 0;
            ExplorerKeyCommand? lastCommand = null;
            view.ActivateRequested += (_, _) => activations++;
            view.CommandRequested += (_, command) => { commands++; lastCommand = command; };
            view.ApplyClickSettings(true, true);
            view.SingleClickDelay = TimeSpan.FromMilliseconds(150);

            view.ScheduleOpenForTests(preview);
            Check(view.HasPendingSingleClickOpen && activations == 0,
                "Single-click open fired before the double-click interval elapsed.");
            view.CompletePendingOpenForTests();
            view.CompletePendingOpenForTests();
            Check(activations == 1 && !view.HasPendingSingleClickOpen,
                "The reserved single-click open did not fire exactly once.");

            view.ScheduleOpenForTests(preview);
            Check(view.ActionFromSecondPressForTests(preview), "The second press did not reserve a rename.");
            Check(activations == 1 && commands == 1 && lastCommand == ExplorerKeyCommand.Rename &&
                !view.HasPendingSingleClickOpen, "A double click did not become one rename and cancel the open.");
            Check(!view.ActionFromSecondPressForTests(preview) && commands == 1,
                "The second press issued a duplicate rename.");
            view.CompletePendingOpenForTests();
            Check(activations == 1, "The cancelled open fired after the rename.");

            foreach (bool tiles in new[] { false, true })
            {
                view.SetTileView(tiles);
                view.ApplyClickSettings(true, true, propertiesOnDoubleClick: true);
                view.ScheduleOpenForTests(preview);
                Check(view.ActionFromSecondPressForTests(preview) && lastCommand == ExplorerKeyCommand.Properties &&
                    !view.HasPendingSingleClickOpen, "The configured double-click action did not request properties.");
                view.CompletePendingOpenForTests();
                Check(activations == 1, "A double-click for properties also opened the item.");
            }

            string? requestedPath = null;
            IntPtr requestedOwner = IntPtr.Zero;
            ApartmentState workerApartment = ApartmentState.Unknown;
            await WindowsProperties.ShowAsync(entry.FullPath, new IntPtr(123), (path, owner) =>
            {
                requestedPath = path;
                requestedOwner = owner;
                workerApartment = Thread.CurrentThread.GetApartmentState();
            });
            Check(requestedPath == entry.FullPath && requestedOwner == new IntPtr(123) && workerApartment == ApartmentState.STA,
                "Properties were not requested for the clicked item on a shell STA worker.");

            var settingsDialog = new SettingsWindow(new UserSettings { SingleClickDoubleClickProperties = true });
            try
            {
                settingsDialog.Show();
                Dispatcher.UIThread.RunJobs();
                var actionBox = settingsDialog.FindControl<ComboBox>("SingleClickActionBox")!;
                var actionPanel = settingsDialog.FindControl<StackPanel>("SingleClickActionPanel")!;
                var singleClickBox = settingsDialog.FindControl<CheckBox>("SingleClickBox")!;
                Check(actionBox.SelectedIndex == 1 && !actionPanel.IsEnabled &&
                    settingsDialog.BuildResult().SingleClickDoubleClickProperties,
                    "The saved double-click action was not preserved while single-click mode was disabled.");
                singleClickBox.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Check(actionPanel.IsEnabled, "The double-click action did not become available with single-click mode.");
                actionBox.SelectedIndex = 0;
                Check(!settingsDialog.BuildResult().SingleClickDoubleClickProperties,
                    "The selected rename action was not saved in the dialog result.");

                settingsDialog.FindControl<TabControl>("Tabs")!.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();
                var folderList = settingsDialog.FindControl<ListBox>("FavoriteFolderList")!;
                var menuList = settingsDialog.FindControl<ListBox>("ContextFavoriteList")!;
                Check(await FindVisualAsync<ListBox>(settingsDialog, list =>
                    ReferenceEquals(list, menuList) && list.Bounds.Height > 200) is not null,
                    "The favorite lists were not laid out.");
                Point? folderPosition = folderList.TranslatePoint(new Point(), settingsDialog);
                Point? menuPosition = menuList.TranslatePoint(new Point(), settingsDialog);
                Check(folderPosition is not null && menuPosition is not null &&
                    folderPosition.Value.X < menuPosition.Value.X &&
                    Math.Abs(folderPosition.Value.Y - menuPosition.Value.Y) < 2 &&
                    folderList.Bounds.Height > 200 && menuList.Bounds.Height > 200,
                    "Favorite lists were not displayed side by side with room to browse.");
            }
            finally { settingsDialog.Close(); }

            view.ScheduleOpenForTests(preview);
            view.ApplyClickSettings(false, true);
            Check(!view.HasPendingSingleClickOpen, "Turning off single-click open kept a pending open.");
            view.CompletePendingOpenForTests();
            Check(activations == 1, "A pending open fired after the mode changed.");

            view.ApplyClickSettings(true, true);
            view.ScheduleOpenForTests(preview);
            view.ResetSelection();
            Check(!view.HasPendingSingleClickOpen, "Changing the selection kept a pending open.");
            view.ScheduleOpenForTests(preview);
            view.SetEntries(new[] { new EntryPreview(entry, cache) });
            Check(!view.HasPendingSingleClickOpen, "Rebinding the entries kept a pending open.");

            window.Close();
            window = null;

            // A 260+ folder is refused with a clear message while long-path support
            // is off; enabling it opens the same folder without leaving the previous view.
            string longFolder = Path.Combine(sandbox, "click-long-한글-🐱");
            for (int level = 0; level < 6; level++)
                longFolder = Path.Combine(longFolder, $"긴폴더-{level}-abcdefghijklmnopqrstuvwxyz-" + new string('k', 16));
            Directory.CreateDirectory(PathPolicy.ToExtendedPath(longFolder));
            policyTab = new ExplorerTab(false, action => Dispatcher.UIThread.Post(action), 1, null, null, longPathsEnabled: false);
            await policyTab.NavigateAsync(longFolder);
            Check(policyTab.CurrentPath is null && policyTab.Error is not null && policyTab.Error.Contains("긴 경로", StringComparison.Ordinal),
                "A long path opened although long-path support was off.");
            policyTab.LongPathsEnabled = true;
            await policyTab.NavigateAsync(longFolder);
            Dispatcher.UIThread.RunJobs();
            Check(policyTab.Error is null && string.Equals(policyTab.CurrentPath, longFolder, StringComparison.OrdinalIgnoreCase),
                $"A long path could not be opened after enabling the setting: {policyTab.Error}");
        }
        finally
        {
            try { window?.Close(); } catch (Exception) { }
            policyTab?.Dispose();
            cache.Dispose();
        }
    }

    internal static async Task RunViewIntegrationTests(string sandbox)
    {
        // Two tabs of one window resolve icons through the same shared store; a
        // budget reduction is visible from both views immediately.
        var shared = new PreviewBitmapStore(256);
        var post = new Action<Action>(action => Dispatcher.UIThread.Post(action));
        using (var first = new ExplorerTab(false, post, 1, null, null, true, shared))
        using (var second = new ExplorerTab(false, post, 1, null, null, true, shared))
        {
            Check(ReferenceEquals(first.Cache.Store, shared) && ReferenceEquals(second.Cache.Store, shared),
                "Two tabs did not share the window's bitmap store.");
            Check(first.Cache.Store.BudgetBytes == 256L * 1024 * 1024, "The shared store did not start at the configured budget.");
            shared.SetBudget(64);
            Check(first.Cache.Store.BudgetBytes == 64L * 1024 * 1024 && second.Cache.Store.UsedBytes <= 64L * 1024 * 1024,
                "Reducing the shared budget was not reflected in both views.");
        }

        // Long-path parent navigation stays possible while the setting is off; an
        // arbitrary other long path is rejected with guidance.
        string longDeep = Path.Combine(sandbox, "integration-long-한글");
        for (int level = 0; level < 6; level++)
            longDeep = Path.Combine(longDeep, $"단계-{level}-abcdefghijklmnopqrstuvwxyz-" + new string('m', 18));
        string longParent = PathPolicy.Parent(longDeep)!;
        Check(longParent.Length >= 260, "The long-path parent fixture was not still long.");
        Directory.CreateDirectory(PathPolicy.ToExtendedPath(longDeep));
        using (var tab = new ExplorerTab(false, post, 1, null, null, true))
        {
            await tab.NavigateAsync(longDeep);
            Check(tab.Error is null && tab.CurrentPath == longDeep, "The long folder could not be opened first.");
            tab.LongPathsEnabled = false;
            await tab.NavigateAsync(longParent);
            Check(tab.Error is null && string.Equals(tab.CurrentPath, longParent, StringComparison.OrdinalIgnoreCase),
                $"Leaving a long folder for its still-long parent was blocked: {tab.Error}");
            await tab.NavigateAsync(longDeep);
            Check(tab.Error is not null && tab.Error.Contains("긴 경로", StringComparison.Ordinal) &&
                string.Equals(tab.CurrentPath, longParent, StringComparison.OrdinalIgnoreCase),
                "Entering another long path while the setting is off was not refused without moving.");
        }

        // MainWindow: recent limit, highlight preference, tile spacing and save-on-exit.
        string storeDirectory = Path.Combine(sandbox, "integration-window");
        Directory.CreateDirectory(storeDirectory);
        var store = new SettingsStore(storeDirectory);
        string root = Path.Combine(sandbox, "integration-folders");
        var folders = new List<string>();
        for (int index = 0; index < 8; index++)
        {
            string folder = Path.Combine(root, $"folder-{index:D2}");
            Directory.CreateDirectory(folder);
            folders.Add(folder);
        }
        string child = Path.Combine(folders[0], "child");
        Directory.CreateDirectory(child);
        store.Save(new UserSettings
        {
            LastLocation = folders[0],
            SaveRecentOnExit = true,
            HighlightRecentFolders = true,
            RecentLimit = 20,
            TileItemSpacing = 8,
            ListItemSpacing = 2
        });
        store.SaveRecent([folders[7]]);

        MainWindow? window = null;
        try
        {
            window = new MainWindow(null, store);
            window.Show();
            for (int i = 0; i < 200 && window.ActiveTab?.CurrentPath is null; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15);
            }
            Dispatcher.UIThread.RunJobs();
            Check(window.RecentItems.SequenceEqual([folders[0], folders[7]]),
                "The saved recent history was not loaded once when saving on exit is enabled.");

            ExplorerTab tab = window.ActiveTab!;
            await tab.NavigateAsync(child);
            await tab.NavigateAsync(folders[0]);
            Dispatcher.UIThread.RunJobs();
            Check(window.RecentItems.First() == folders[0] && window.RecentItems.Contains(child),
                "Navigating did not record the folders in newest-first order.");
            Check(store.LoadRecent().SequenceEqual([folders[7]]),
                "Navigation wrote recent.json before the window closed.");
            EntryPreview childPreview = tab.Preview.AllEntries.Single(entry => entry.Name == "child");
            Check(childPreview.IsRecentFolder, "A recent folder was not highlighted.");

            for (int index = 1; index < 8; index++)
            {
                await tab.NavigateAsync(folders[index]);
            }
            await tab.NavigateAsync(child);
            await tab.NavigateAsync(folders[0]);
            Dispatcher.UIThread.RunJobs();
            Check(window.RecentItems.Count == 9 && window.RecentItems.Contains(folders[7]) && window.RecentItems.Contains(child) &&
                window.RecentItems.Take(5).Contains(child),
                "The recent list did not contain the visited folders and loaded history.");

            window.SettingsForTests.RecentLimit = 5;
            window.SettingsForTests.HighlightRecentFolders = false;
            window.SettingsForTests.TileItemSpacing = 16;
            window.SettingsForTests.FontSize = 16;
            await window.ApplySettingsAsync();
            Dispatcher.UIThread.RunJobs();
            Check(window.RecentItems.Count == 5 && window.RecentItems[0] == folders[0],
                "Shrinking the recent limit was not applied immediately to the sidebar list.");
            Check(tab.Preview.AllEntries.All(entry => !entry.IsRecentFolder),
                "Turning off recent highlighting did not clear existing highlights.");
            Check(Math.Abs(tab.Preview.TileCellWidth - (124 + 2 * 16)) < 0.01,
                "The tile cell width did not follow the changed tile spacing.");
            Check(window.Resources.TryGetValue("TileItemWidth", out object? tileWidth) &&
                tileWidth is double width && Math.Abs(width - (124 + 16)) < 0.01,
                "The tile item width resource did not match the spacing calculation.");

            Button viewToggle = window.FindControl<Button>("ViewToggleButton")!;
            Button increaseTile = window.FindControl<Button>("TileLargerButton")!;
            viewToggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Check(window.FindControl<StackPanel>("TileSizeControls")!.IsVisible,
                "Tile size controls were not shown in tile mode.");
            increaseTile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Check(window.SettingsForTests.TileSize == 148 && Math.Abs(tab.Preview.TileCellWidth - (148 + 2 * 16)) < 0.01 &&
                window.Resources.TryGetValue("TileImageSize", out object? tileImage) && tileImage is double imageSize && imageSize == 120 &&
                store.Load().TileSize == 148, "Changing tile size did not update layout, image size, and saved preferences.");
            window.ChangeTileSize(1000);
            Check(window.SettingsForTests.TileSize == 244, "Tile size exceeded its upper bound.");
            window.ChangeTileSize(-1000);
            Check(window.SettingsForTests.TileSize == 76, "Tile size fell below its lower bound.");
            window.ChangeTileSize(48);
            viewToggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Check(!window.FindControl<StackPanel>("TileSizeControls")!.IsVisible,
                "Tile size controls remained visible in list mode.");

            window.SettingsForTests.HighlightRecentFolders = true;
            await window.ApplySettingsAsync();
            Dispatcher.UIThread.RunJobs();
            Check(tab.Preview.AllEntries.Single(entry => entry.Name == "child").IsRecentFolder,
                "Re-enabling recent highlighting did not restore existing highlights.");

            // The highlight fills the whole details row and tile, using a configurable color
            // and a contrasting text color; selection and hover keep their own state.
            window.SettingsForTests.FontSize = 13;
            window.SettingsForTests.TileItemSpacing = 8;
            await window.ApplySettingsAsync();
            await Task.Delay(150);
            Dispatcher.UIThread.RunJobs();
            Border? recentRow = await WaitForRecentRowAsync(tab, color =>
                color == Color.Parse("#B9DCFF") || color == Color.Parse("#245781"));
            Color defaultHighlight = (recentRow?.Background as SolidColorBrush)?.Color ?? Colors.Transparent;
            Check(recentRow is not null && defaultHighlight != Colors.Transparent &&
                (defaultHighlight == Color.Parse("#B9DCFF") || defaultHighlight == Color.Parse("#245781")),
                "A recent folder row did not fill its whole background with the theme highlight color.");
            Color defaultColor = ((SolidColorBrush)recentRow!.Background!).Color;
            TextBlock? recentName = recentRow.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(text => text.Classes.Contains("fileName"));
            Check(recentName?.Foreground is SolidColorBrush { Color: var defaultForeground } &&
                defaultForeground == ContrastColor(defaultColor),
                "Recent row text did not use the contrasting foreground color.");
            Check(recentRow.BorderThickness.Left == 0, "The old left-only highlight bar is still present.");

            window.SettingsForTests.RecentFolderBackground = "#FFCC00";
            await window.ApplySettingsAsync();
            recentRow = await WaitForRecentRowAsync(tab, color => color == Color.Parse("#FFCC00"));
            recentName = recentRow?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(text => text.Classes.Contains("fileName"));
            Check(recentRow?.Background is SolidColorBrush { Color: var customHighlight } && customHighlight == Color.Parse("#FFCC00"),
                "A custom recent-folder color was not applied to the whole details row.");
            Check(recentName?.Foreground is SolidColorBrush { Color: var customForeground } && customForeground == Colors.Black,
                "The custom bright recent-folder color did not choose black text.");

            tab.SetTileView(true);
            await Task.Delay(80);
            Dispatcher.UIThread.RunJobs();
            Border? recentTile = await FindVisualAsync<Border>(tab.Preview,
                border => border.Classes.Contains("tile") && border.Classes.Contains("recent"));
            Check(recentTile?.Background is SolidColorBrush { Color: var tileHighlight } && tileHighlight == Color.Parse("#FFCC00"),
                "The custom recent-folder color did not fill the whole tile.");
            TextBlock? tileName = recentTile?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(text => text.Classes.Contains("tileName"));
            Check(tileName?.Foreground is SolidColorBrush { Color: var tileForeground } && tileForeground == Colors.Black,
                "The recent tile did not choose the contrasting text color.");
            tab.SelectAll();
            await Task.Delay(80);
            Dispatcher.UIThread.RunJobs();
            recentTile = await FindVisualAsync<Border>(tab.Preview,
                border => border.Classes.Contains("tile") && border.Classes.Contains("recent"));
            tileName = recentTile?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(text => text.Classes.Contains("tileName"));
            Check(recentTile is not null && recentTile.Classes.Contains("selected") &&
                recentTile.Background is SolidColorBrush { Color: var selectedTile } && selectedTile != Color.Parse("#FFCC00") &&
                tileName?.Foreground is SolidColorBrush { Color: var selectedForeground } && selectedForeground != Colors.Black,
                "Selection did not override the recent tile highlight and text color.");
            tab.Preview.ClearSelection();
            await Task.Delay(80);
            Dispatcher.UIThread.RunJobs();
            recentTile = await FindVisualAsync<Border>(tab.Preview,
                border => border.Classes.Contains("tile") && border.Classes.Contains("recent"));
            Color restoredTile = (recentTile?.Background as SolidColorBrush)?.Color ?? Colors.Transparent;
            Check(recentTile?.Background is SolidColorBrush && restoredTile == Color.Parse("#FFCC00"),
                "Deselecting did not restore the recent tile highlight.");

            // With no highlight color, a custom explorer background selects a matching default.
            tab.SetTileView(false);
            window.SettingsForTests.RecentFolderBackground = null;
            window.SettingsForTests.ExplorerBackground = "#202020";
            await window.ApplySettingsAsync();
            recentRow = await WaitForRecentRowAsync(tab, color => color == Color.Parse("#245781"));
            recentName = recentRow?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(text => text.Classes.Contains("fileName"));
            Color darkHighlight = (recentRow?.Background as SolidColorBrush)?.Color ?? Colors.Transparent;
            Color darkForeground = (recentName?.Foreground as SolidColorBrush)?.Color ?? Colors.Transparent;
            Check(darkHighlight == Color.Parse("#245781") && darkForeground == Colors.White,
                "A custom dark explorer background did not choose the dark recent highlight and white text.");

            // Restoring both defaults returns the highlight brush to the theme dictionary.
            window.SettingsForTests.RecentFolderBackground = null;
            window.SettingsForTests.ExplorerBackground = null;
            await window.ApplySettingsAsync();
            await Task.Delay(80);
            Dispatcher.UIThread.RunJobs();
            Check(window.ExplorerBorder.Resources.Count == 0,
                "Resetting the highlight color left a local override behind.");
            recentRow = await WaitForRecentRowAsync(tab, color =>
                color == Color.Parse("#B9DCFF") || color == Color.Parse("#245781"));
            Color restoredHighlight = (recentRow?.Background as SolidColorBrush)?.Color ?? Colors.Transparent;
            Check(restoredHighlight == Color.Parse("#B9DCFF") || restoredHighlight == Color.Parse("#245781"),
                "The theme default recent highlight was not restored.");
        }
        finally
        {
            window?.Close();
            Dispatcher.UIThread.RunJobs();
        }
        Check(store.LoadRecent().FirstOrDefault() == folders[0] && store.LoadRecent().Count == 5,
            "Closing the window did not save the limited recent history once.");
        UserSettings saved = store.Load();
        Check(saved.RecentLimit == 5 && saved.HighlightRecentFolders && saved.TileItemSpacing == 8 && saved.FontSize == 13 &&
            saved.RecentFolderBackground is null && saved.ExplorerBackground is null,
            "The in-memory settings were not persisted with the window close.");

        // With saving off, navigation is not written to disk and another window does not see it.
        string offDirectory = Path.Combine(sandbox, "integration-window-off");
        Directory.CreateDirectory(offDirectory);
        var offStore = new SettingsStore(offDirectory);
        offStore.Save(new UserSettings { SaveRecentOnExit = false, LastLocation = folders[0] });
        offStore.SaveRecent([folders[7]]);
        MainWindow? offWindow = null;
        try
        {
            offWindow = new MainWindow(null, offStore);
            offWindow.Show();
            for (int i = 0; i < 200 && offWindow.ActiveTab?.CurrentPath is null; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15);
            }
            Dispatcher.UIThread.RunJobs();
            Check(offWindow.RecentItems.SequenceEqual([folders[0]]) && !offWindow.RecentItems.Contains(folders[7]),
                "Saved recent history was loaded although saving on exit is off.");
            await offWindow.ActiveTab!.NavigateAsync(child);
            Dispatcher.UIThread.RunJobs();
            Check(offStore.LoadRecent().SequenceEqual([folders[7]]),
                "A window with saving off changed recent.json while navigating.");
        }
        finally
        {
            try { offWindow?.Close(); } catch (Exception) { }
            Dispatcher.UIThread.RunJobs();
        }
        Check(offStore.LoadRecent().SequenceEqual([folders[7]]),
            "Closing a window with saving off changed recent.json.");
    }

    private static void MovePointerOver(Window window, ExplorerView view, EntryPreview preview, bool tiles,
        KeyModifiers modifiers = KeyModifiers.None, RawInputModifiers buttons = RawInputModifiers.None,
        PointerType pointerType = PointerType.Mouse)
    {
        string rowClass = tiles ? "tile" : "detailsRow";
        Border row = view.GetVisualDescendants().OfType<Border>().First(border =>
            border.Classes.Contains(rowClass) && ReferenceEquals(border.DataContext, preview));
        var pointer = new Pointer(1, pointerType, true);
        var args = new PointerEventArgs(InputElement.PointerMovedEvent, row, pointer, window, new Point(10, 10), 0,
            new PointerPointProperties(buttons, PointerUpdateKind.Other), modifiers);
        row.RaiseEvent(args);
    }

    private static async Task<Border?> WaitForRecentRowAsync(ExplorerTab tab, Func<Color, bool>? colorMatches = null)
    {
        for (int attempt = 0; attempt < 300; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            Border? row = tab.Preview.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(border => border.Classes.Contains("detailsRow") && border.Classes.Contains("recent"));
            if (row?.Background is SolidColorBrush brush && (colorMatches is null || colorMatches(brush.Color))) return row;
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
        return null;
    }

    private static async Task<T?> FindVisualAsync<T>(Visual root, Func<T, bool> match) where T : Visual
    {
        for (int attempt = 0; attempt < 80; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            T? found = root.GetVisualDescendants().OfType<T>().FirstOrDefault(match);
            if (found is not null) return found;
            await Task.Delay(15);
        }
        return null;
    }

    private static Color ContrastColor(Color background)
    {
        static double Linear(byte channel)
        {
            double value = channel / 255.0;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        double luminance = 0.2126 * Linear(background.R) + 0.7152 * Linear(background.G) + 0.0722 * Linear(background.B);
        double whiteContrast = 1.05 / (luminance + 0.05);
        double blackContrast = (luminance + 0.05) / 0.05;
        return whiteContrast >= blackContrast ? Colors.White : Colors.Black;
    }
}
