using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NKExplorer.Configuration;
using NKExplorer.Core;
using NKExplorer.FileOperations;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;
using Button = Avalonia.Controls.Button;
using MenuItem = Avalonia.Controls.MenuItem;
using DragDropEffects = Avalonia.Input.DragDropEffects;
using TextBox = Avalonia.Controls.TextBox;

namespace NKExplorer.SmokeTests;

/// <summary>Split workspace rules, folder menu commands, drop policy and split persistence.</summary>
internal static class SplitViewTests
{
    internal static async Task TestDropPolicy(string sandbox)
    {
        const DragDropEffects both = DragDropEffects.Copy | DragDropEffects.Move;
        string root = Path.Combine(sandbox, "drop-policy");
        string sourceDir = Path.Combine(root, "src");
        string siblingDir = Path.Combine(root, "srcbar");
        string targetDir = Path.Combine(root, "dst");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(siblingDir);
        Directory.CreateDirectory(targetDir);
        string file = Path.Combine(sourceDir, "a.txt");
        File.WriteAllText(file, "a");

        DropDecision same = DropPolicy.Decide([file], targetDir, both, control: false, shift: false);
        Check(same.Allowed && same.Move && same.Target == targetDir, "A same-drive drop should move.");
        DropDecision ctrl = DropPolicy.Decide([file], targetDir, both, control: true, shift: false);
        Check(ctrl.Allowed && !ctrl.Move, "Ctrl should copy on the same drive.");
        DropDecision bothKeys = DropPolicy.Decide([file], targetDir, both, control: true, shift: true);
        Check(bothKeys.Allowed && !bothKeys.Move, "Ctrl+Shift should prefer copying.");
        DropDecision shift = DropPolicy.Decide([file], @"Z:\elsewhere", both, control: false, shift: true);
        Check(shift.Allowed && shift.Move, "Shift should move even across drives.");
        DropDecision cross = DropPolicy.Decide([file], @"Z:\elsewhere", both, control: false, shift: false);
        Check(cross.Allowed && !cross.Move, "A different-drive drop should copy.");
        DropDecision mixed = DropPolicy.Decide([file, @"Z:\elsewhere\b.txt"], targetDir, both, control: false, shift: false);
        Check(mixed.Allowed && !mixed.Move, "A mixed-drive selection should copy.");
        DropDecision uncSame = DropPolicy.Decide([@"\\server\share\a\f.txt"], @"\\SERVER\share\b", both, false, false);
        Check(uncSame.Allowed && uncSame.Move, "UNC sources on one share should move.");
        DropDecision uncDifferent = DropPolicy.Decide([@"\\server\share\a\f.txt"], @"\\server\other\b", both, false, false);
        Check(uncDifferent.Allowed && !uncDifferent.Move, "UNC sources on a different share should copy.");

        Check(!DropPolicy.Decide([file], targetDir, DragDropEffects.Copy, false, false).Allowed,
            "A same-drive move was allowed although only Copy was offered.");
        Check(!DropPolicy.Decide([file], @"Z:\elsewhere", DragDropEffects.Move, false, false).Allowed,
            "A cross-drive copy was allowed although only Move was offered.");
        Check(!DropPolicy.Decide([sourceDir], sourceDir, both, false, false).Allowed,
            "Dropping a folder onto itself was allowed.");
        Check(!DropPolicy.Decide([sourceDir], Path.Combine(sourceDir, "sub"), both, control: true, shift: false).Allowed,
            "Copying a folder into its own subfolder was allowed.");
        Check(!DropPolicy.Decide([file], sourceDir, both, false, false).Allowed,
            "Moving a file into its current folder was allowed.");
        Check(DropPolicy.Decide([file], sourceDir, both, control: true, shift: false).Allowed,
            "Copying a file into its current folder should create a copy.");
        Check(DropPolicy.Decide([sourceDir], siblingDir, both, control: true, shift: false).Allowed,
            "A sibling whose name shares a prefix was misread as a descendant.");
        Check(!DropPolicy.Decide([], targetDir, both, false, false).Allowed, "An empty drop was allowed.");
        Check(!DropPolicy.Decide([file], null, both, false, false).Allowed, "A drop without a target was allowed.");
        Check(!DropPolicy.Decide(["bad\0path"], targetDir, both, false, false).Allowed, "An invalid source path was allowed.");
        Check(!DropPolicy.Decide([file], "bad\0target", both, false, false).Allowed, "An invalid target path was allowed.");

        // Real temporary file copy and move through the shell operation entry point.
        string copyDir = Path.Combine(root, "real-copy");
        string moveDir = Path.Combine(root, "real-move");
        Directory.CreateDirectory(copyDir);
        Directory.CreateDirectory(moveDir);
        Check(await ShellFileOperations.CopyAsync([file], copyDir, move: false, IntPtr.Zero),
            "The real copy operation did not complete.");
        Check(File.Exists(file) && File.Exists(Path.Combine(copyDir, "a.txt")),
            "A copy did not keep the source or write the destination.");
        string moveFile = Path.Combine(sourceDir, "move-me.txt");
        File.WriteAllText(moveFile, "m");
        Check(await ShellFileOperations.CopyAsync([moveFile], moveDir, move: true, IntPtr.Zero),
            "The real move operation did not complete.");
        Check(!File.Exists(moveFile) && File.Exists(Path.Combine(moveDir, "move-me.txt")),
            "A real move did not remove the source or create the destination.");
        Console.WriteLine("  INFO cross-drive physical copy/move was not executed; only the volume policy was checked with virtual paths.");

        // Workspace target/open rules that need no graphics platform.
        Check(ExplorerWorkspace.SlotOf(2, 0) == (0, 0, 1, 1) && ExplorerWorkspace.SlotOf(2, 1) == (0, 2, 1, 1),
            "Two-pane layout slots changed.");
        Check(ExplorerWorkspace.SlotOf(3, 0) == (0, 0, 3, 1) && ExplorerWorkspace.SlotOf(3, 1) == (0, 2, 1, 1) &&
            ExplorerWorkspace.SlotOf(3, 2) == (2, 2, 1, 1), "Three-pane layout slots changed.");
        Check(ExplorerWorkspace.SlotOf(4, 0) == (0, 0, 1, 1) && ExplorerWorkspace.SlotOf(4, 1) == (0, 2, 1, 1) &&
            ExplorerWorkspace.SlotOf(4, 2) == (2, 0, 1, 1) && ExplorerWorkspace.SlotOf(4, 3) == (2, 2, 1, 1),
            "Four-pane layout slots changed.");
    }

    internal static async Task RunSplitViewUiTests(string sandbox)
    {
        var post = new Action<Action>(action => Dispatcher.UIThread.Post(action));
        var shared = new PreviewBitmapStore(256);
        var created = new List<ExplorerTab>();
        ExplorerTab Factory()
        {
            var tab = new ExplorerTab(false, post, 1, null, null, true, shared);
            created.Add(tab);
            return tab;
        }

        // 1 -> 2 -> 3 -> 4 -> 2 -> 1, limits and retained active pane.
        var workspace = new ExplorerWorkspace(Factory);
        var discarded = new List<ExplorerTab>();
        workspace.PaneDiscarded += pane => discarded.Add(pane);
        Check(workspace.Panes.Count == 1 && !workspace.IsSplit, "A new workspace should have one view.");
        workspace.ActivePane.SetPendingPath(@"C:\stage\one");
        workspace.SetSplitCount(2);
        Check(workspace.Panes.Count == 2 && workspace.Panes[1].PendingPath == @"C:\stage\one",
            "Growing to two panes did not create an independent view of the active path.");
        workspace.SetSplitCount(3);
        workspace.SetSplitCount(4);
        Check(workspace.Panes.Count == 4 && workspace.Panes.All(pane => pane.PendingPath == @"C:\stage\one"),
            "Growing to four panes lost the split path or count.");
        workspace.SetSplitCount(99);
        Check(workspace.Panes.Count == 4, "The split count exceeded four.");
        ExplorerTab p0 = workspace.Panes[0], p1 = workspace.Panes[1], p2 = workspace.Panes[2], p3 = workspace.Panes[3];
        Check(ReferenceEquals(workspace.TargetForOpen(true, p0), p0) &&
            ReferenceEquals(workspace.TargetForOpen(false, p0), p1) &&
            ReferenceEquals(workspace.TargetForOpen(true, p1), p0) &&
            ReferenceEquals(workspace.TargetForOpen(false, p1), p1) &&
            ReferenceEquals(workspace.TargetForOpen(true, p2), p2) &&
            ReferenceEquals(workspace.TargetForOpen(false, p2), p3) &&
            ReferenceEquals(workspace.TargetForOpen(true, p3), p2) &&
            ReferenceEquals(workspace.TargetForOpen(false, p3), p3),
            "Four-pane left/right targets did not use the same row and column.");

        workspace.Select(2);
        workspace.SetSplitCount(2);
        Check(workspace.Panes.SequenceEqual([p0, p2]) && workspace.ActivePaneIndex == 1 && workspace.ActivePane == p2,
            "Shrinking to two panes did not keep the active pane and the first position.");
        Check(p1.IsDisposed && p3.IsDisposed && discarded.Count == 2, "Discarded panes were not disposed.");
        workspace.SetSplitCount(0);
        Check(workspace.Panes.Count == 1 && workspace.ActivePane == p2, "Shrinking to one pane lost the active pane.");

        // Three-pane target rules use the last active right pane, defaulting to top-right.
        var three = new ExplorerWorkspace(Factory);
        three.SetSplitCount(3);
        ExplorerTab t0 = three.Panes[0], t1 = three.Panes[1], t2 = three.Panes[2];
        Check(ReferenceEquals(three.TargetForOpen(false, t0), t1) && ReferenceEquals(three.TargetForOpen(true, t0), t0),
            "Three-pane left targets are wrong before a right pane was used.");
        three.Select(2);
        Check(ReferenceEquals(three.TargetForOpen(false, t0), t2), "The last active right pane was not reused.");
        Check(ReferenceEquals(three.TargetForOpen(true, t1), t0) && ReferenceEquals(three.TargetForOpen(false, t1), t1) &&
            ReferenceEquals(three.TargetForOpen(true, t2), t0) && ReferenceEquals(three.TargetForOpen(false, t2), t2),
            "Three-pane right-row targets are wrong.");
        ExplorerTab[] threePanes = three.Panes.ToArray();
        three.Dispose();
        Check(threePanes.All(pane => pane.IsDisposed) && !three.Panes.Any() && workspace.Panes.Count == 1,
            "Disposing a workspace left panes alive.");

        // Restore keeps saved order and pending paths without loading anything yet.
        var restored = new ExplorerWorkspace(Factory);
        restored.Restore([@"C:\r\a", @"C:\r\b", @"C:\r\c"], 1);
        Check(restored.Panes.Count == 3 && restored.ActivePaneIndex == 1 &&
            restored.Panes.Select(pane => pane.PendingPath).SequenceEqual([@"C:\r\a", @"C:\r\b", @"C:\r\c"]),
            "Restoring a split layout changed its paths or active pane.");
        ExplorerTab[] restoredPanes = restored.Panes.ToArray();
        restored.Dispose();
        Check(restoredPanes.All(pane => pane.IsDisposed), "Disposing a restored workspace left panes alive.");

        // Shell-menu composition keeps app commands above loading, loaded and error states.
        int invoked = 0;
        var commands = new List<ShellContextAppCommand>
        {
            new("왼쪽 뷰에서 열기", () => invoked++),
            new("오른쪽 뷰에서 열기", () => invoked += 10)
        };
        var host = new MenuItem();
        ShellContextMenu.FillLoading(host.Items, commands);
        Check(host.Items.Count == 4 && host.Items[0] is MenuItem { Header: "왼쪽 뷰에서 열기" } &&
            host.Items[1] is MenuItem { Header: "오른쪽 뷰에서 열기" } && host.Items[2] is Separator &&
            host.Items[3] is MenuItem { IsEnabled: false }, "App commands were not on top while loading.");
        ((MenuItem)host.Items[0]!).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(invoked == 1, "An app command was not invoked.");
        var shellItems = new List<MenuItem> { new() { Header = "속성" } };
        ShellContextMenu.FillLoaded(host.Items, commands, shellItems);
        Check(host.Items.Count == 4 && host.Items[0] is MenuItem { Header: "왼쪽 뷰에서 열기" } &&
            host.Items[2] is Separator && host.Items[3] is MenuItem { Header: "속성" },
            "Loading the shell menu removed or reordered app commands.");
        ((MenuItem)host.Items[1]!).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(invoked == 11, "The second app command was not invoked after loading.");
        var failure = new InvalidOperationException("boom");
        Exception? shown = null;
        ShellContextMenu.FillError(host.Items, commands, failure, error => shown = error);
        Check(host.Items.Count == 4 && host.Items[0] is MenuItem { Header: "왼쪽 뷰에서 열기" } &&
            host.Items[1] is MenuItem { Header: "오른쪽 뷰에서 열기" } && host.Items[2] is Separator &&
            host.Items[3] is MenuItem, "A shell error removed app commands.");
        ((MenuItem)host.Items[3]!).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(ReferenceEquals(shown, failure), "The menu error details were not reachable.");

        // MainWindow split navigation, independent state, menu conditions, targets and persistence.
        string root = Path.Combine(sandbox, "split-window");
        string dirA = Path.Combine(root, "A"), dirB = Path.Combine(root, "B"), dirC = Path.Combine(root, "C"), dirD = Path.Combine(root, "D");
        foreach (string folder in new[] { dirA, dirB, dirC, dirD }) Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(dirA, "alpha.txt"), "a");
        File.WriteAllText(Path.Combine(dirA, "beta.txt"), "b");
        Directory.CreateDirectory(Path.Combine(dirA, "folderChild"));
        File.WriteAllText(Path.Combine(dirD, "delta.txt"), "d");
        string storeDirectory = Path.Combine(root, "settings");
        Directory.CreateDirectory(storeDirectory);
        var store = new SettingsStore(storeDirectory);
        store.Save(new UserSettings { LastLocation = dirA, RecentLimit = 20 });
        var windows = new List<MainWindow>();
        try
        {
            MainWindow window = new(null, store);
            windows.Add(window);
            window.Show();
            await WaitUntil(() => window.ActiveTab?.CurrentPath == dirA, "The first split window did not open the starting folder.");
            ExplorerWorkspace first = window.ActiveWorkspace!;
            Check(ReferenceEquals(window.FindControl<ContentControl>("ContentHost")!.Content, first.Host),
                "The workspace host was not placed in the content area.");
            IReadOnlyList<FileEntry> folderOnly =
                [new FileEntry("folderChild", Path.Combine(dirA, "folderChild"), true, 0, DateTimeOffset.Now, FileAttributes.Directory)];
            IReadOnlyList<FileEntry> fileOnly =
                [new FileEntry("alpha.txt", Path.Combine(dirA, "alpha.txt"), false, 1, DateTimeOffset.Now, FileAttributes.Normal)];
            Check(window.BuildFolderOpenCommands(first, first.ActivePane, false, folderOnly) is null,
                "A single view offered split open commands.");
            Check(ReferenceEquals(window.ActiveTab, first.ActivePane), "ActiveTab did not return the active pane.");

            await window.SetSplitCountAsync(2);
            Check(first.Panes.Count == 2 && first.ActivePaneIndex == 0, "The window did not split into two panes.");
            await WaitUntil(() => first.Panes[1].CurrentPath == dirA, "The new pane did not load the active path.");
            Check(first.Panes[0].CurrentPath == dirA && first.Panes[1].CurrentPath == dirA,
                "The two panes did not start at the same folder.");
            IReadOnlyList<ShellContextAppCommand>? appCommands =
                window.BuildFolderOpenCommands(first, first.Panes[0], false, folderOnly);
            Check(appCommands is { Count: 2 } && appCommands[0].Header == "왼쪽 뷰에서 열기" &&
                appCommands[1].Header == "오른쪽 뷰에서 열기", "A single folder in a split view did not offer both commands.");
            Check(window.BuildFolderOpenCommands(first, first.Panes[0], true, folderOnly) is null,
                "The background offered split open commands.");
            Check(window.BuildFolderOpenCommands(first, first.Panes[0], false, fileOnly) is null,
                "A file offered split open commands.");
            Check(window.BuildFolderOpenCommands(first, first.Panes[0], false, [folderOnly[0], folderOnly[0]]) is null,
                "Multiple selected items offered split open commands.");

            await window.OpenFolderInPaneAsync(first, first.Panes[0], Path.Combine(dirA, "folderChild"), openInLeft: false);
            Check(first.Panes[1].CurrentPath == Path.Combine(dirA, "folderChild") && first.Panes[0].CurrentPath == dirA,
                "Opening in the right view changed the wrong pane or focus.");
            await first.Panes[1].NavigateAsync(dirC);
            await window.OpenFolderInPaneAsync(first, first.Panes[1], Path.Combine(dirA, "folderChild"), openInLeft: true);
            Check(first.Panes[0].CurrentPath == Path.Combine(dirA, "folderChild") && first.Panes[1].CurrentPath == dirC,
                "Opening in the left view changed the wrong pane.");

            // Independent navigation, history, filter and selection per pane.
            await first.Panes[0].NavigateAsync(dirA);
            await first.Panes[1].NavigateAsync(dirA);
            await first.Panes[0].NavigateAsync(dirB);
            await first.Panes[1].NavigateAsync(dirC);
            Check(first.Panes[0].CurrentPath == dirB && first.Panes[1].CurrentPath == dirC,
                "Panels did not navigate independently.");
            await first.Panes[0].GoBackAsync();
            Check(first.Panes[0].CurrentPath == dirA && first.Panes[1].CurrentPath == dirC,
                "One pane's history navigation affected the other pane.");
            await first.Panes[0].NavigateAsync(dirA);
            await first.Panes[1].NavigateAsync(dirD);
            Dispatcher.UIThread.RunJobs();
            Check(first.Panes[0].Preview.BackgroundPath == dirA && first.Panes[1].Preview.BackgroundPath == dirD,
                "The background drop path was not committed with the folder.");
            Check(DropPolicy.Decide([Path.Combine(dirA, "alpha.txt")], first.Panes[1].Preview.BackgroundPath,
                DragDropEffects.Copy | DragDropEffects.Move, false, false).Allowed,
                "Dropping on the empty background was not accepted.");
            Check(!DropPolicy.Decide([Path.Combine(dirA, "alpha.txt")], first.Panes[0].Preview.BackgroundPath,
                DragDropEffects.Copy | DragDropEffects.Move, false, false).Allowed,
                "Moving a file onto its own folder background was not refused.");
            await first.Panes[0].SetFilterAsync("alpha");
            Check(first.Panes[0].ItemCount == 1 && first.Panes[1].Filter.Length == 0 && first.Panes[1].ItemCount == 1,
                "A filter leaked from one pane to another.");
            await first.Panes[0].SetFilterAsync(string.Empty);
            Dispatcher.UIThread.RunJobs();
            first.Panes[0].SelectAll();
            Check(first.Panes[0].SelectedCount == 3 && first.Panes[1].SelectedCount == 0,
                "Selection leaked between panes.");

            // Active pane drives address and status controls; selecting changes ActiveTab.
            first.Select(1);
            Dispatcher.UIThread.RunJobs();
            Check(window.ActiveWorkspace!.ActivePaneIndex == 1 && ReferenceEquals(window.ActiveTab, first.Panes[1]),
                "Selecting a pane did not activate it.");
            Check(window.FindControl<TextBox>("AddressBox")!.Text == dirD,
                "The address bar did not follow the active pane.");
            first.Select(0);

            // Other tab: closing the inactive one must not switch the active tab.
            ExplorerWorkspace extra = await window.AddTabAsync(dirB);
            Check(window.Workspaces.Count == 2 && ReferenceEquals(window.ActiveWorkspace, extra),
                "Adding a tab did not activate the new workspace.");
            await window.ActivateWorkspaceAsync(first);
            ExplorerTab activeBefore = window.ActiveTab!;
            await window.CloseWorkspaceAsync(extra);
            Check(window.Workspaces.Count == 1 && ReferenceEquals(window.ActiveWorkspace, first) &&
                ReferenceEquals(window.ActiveTab, activeBefore), "Closing an inactive tab changed the active tab.");

            // Persist split layouts and active pane on close, then restore them.
            await first.Panes[0].NavigateAsync(dirB);
            await first.Panes[1].NavigateAsync(dirC);
            first.Select(1);
            Dispatcher.UIThread.RunJobs();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            windows.Remove(window);
            UserSettings saved = store.Load();
            Check(saved.TabLayouts.Count == 1 && saved.TabLayouts[0].Paths.SequenceEqual([dirB, dirC]) &&
                saved.TabLayouts[0].ActivePaneIndex == 1 && saved.OpenTabs.SequenceEqual([dirC]) &&
                saved.ActiveTabIndex == 0, "The split layout was not saved with the tab representative.");
            Check(saved.LastLocation == dirC, "The closing location did not follow the active pane.");

            MainWindow reopened = new(null, store);
            windows.Add(reopened);
            reopened.Show();
            await WaitUntil(() => reopened.ActiveTab?.CurrentPath == dirC, "The reopened window did not restore the active pane.");
            ExplorerWorkspace reopenedWorkspace = reopened.Workspaces[0];
            Check(reopenedWorkspace.Panes.Count == 2 && reopenedWorkspace.ActivePaneIndex == 1 &&
                reopenedWorkspace.Panes[0].CurrentPath == dirB && reopenedWorkspace.Panes[1].CurrentPath == dirC,
                "The split panes did not restore their own folders.");

            // Legacy OpenTabs restores single-view tabs; inactive tabs stay lazily unloaded.
            MainWindow legacy = new(null, new SettingsStore(CreateLegacyStore(sandbox, dirA, dirB)));
            legacy.Show();
            await WaitUntil(() => legacy.ActiveTab?.CurrentPath == dirB, "Legacy tabs did not restore the selected tab.");
            Check(legacy.Workspaces.Count == 2 && legacy.Workspaces.All(ws => ws.Panes.Count == 1) &&
                legacy.ActiveWorkspace == legacy.Workspaces[1], "Legacy tabs were not restored as single views.");
            Check(legacy.Workspaces[0].ActivePane.CurrentPath is null &&
                legacy.Workspaces[0].ActivePane.PendingPath == dirA,
                "An inactive restored tab was loaded eagerly.");
            legacy.Close();
            Dispatcher.UIThread.RunJobs();
            reopened.Close();
            Dispatcher.UIThread.RunJobs();
            windows.Remove(legacy);
            windows.Remove(reopened);

            // One inaccessible pane does not block the other pane from restoring.
            string missing = Path.Combine(sandbox, "missing-split-folder-한글");
            if (Directory.Exists(missing)) Directory.Delete(missing, recursive: true);
            string brokenStoreDir = Path.Combine(root, "broken-settings");
            var brokenStore = new SettingsStore(brokenStoreDir);
            brokenStore.Save(new UserSettings
            {
                LastLocation = dirA,
                OpenTabs = [dirA],
                TabLayouts = [new TabLayoutSettings { Paths = [dirA, missing], ActivePaneIndex = 0 }]
            });
            MainWindow partial = new(null, brokenStore);
            partial.Show();
            await WaitUntil(() => partial.ActiveTab?.CurrentPath == dirA, "A missing sibling pane blocked restoring the accessible pane.");
            ExplorerWorkspace partialWorkspace = partial.Workspaces[0];
            Check(partialWorkspace.Panes.Count == 2 && partialWorkspace.Panes[0].CurrentPath == dirA &&
                partialWorkspace.Panes[1].Error is not null && !partialWorkspace.Panes[0].IsDisposed,
                "The inaccessible pane corrupted the restored workspace.");
            partial.Close();
            Dispatcher.UIThread.RunJobs();
            windows.Remove(partial);
        }
        finally
        {
            foreach (MainWindow window in windows.ToArray())
            {
                try { window.Close(); } catch (Exception) { }
            }
            Dispatcher.UIThread.RunJobs();
            shared.Dispose();
        }
    }

    private static string CreateLegacyStore(string sandbox, string dirA, string dirB)
    {
        string directory = Path.Combine(sandbox, "split-window", "legacy-settings");
        Directory.CreateDirectory(directory);
        new SettingsStore(directory).Save(new UserSettings
        {
            LastLocation = dirA,
            OpenTabs = [dirA, dirB],
            ActiveTabIndex = 1
        });
        return directory;
    }

    private static async Task WaitUntil(Func<bool> condition, string message)
    {
        for (int attempt = 0; attempt < 400 && !condition(); attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
        Check(condition(), message);
    }
}
