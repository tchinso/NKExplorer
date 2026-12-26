using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

internal static class MoveUndoTests
{
    internal static void RunHistoryTests(string sandbox)
    {
        string root = Path.Combine(sandbox, "move-undo");
        string source = Path.Combine(root, "원본"), destination = Path.Combine(root, "대상");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destination);
        string a = Path.Combine(source, "file.txt"), folder = Path.Combine(source, "folder");
        string conflict = Path.Combine(source, "conflict.txt");
        File.WriteAllText(a, "original");
        File.WriteAllText(conflict, "source conflict");
        File.WriteAllText(Path.Combine(destination, "conflict.txt"), "keep this");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "nested.txt"), "nested");

        var history = new MoveUndoHistory();
        int notifications = 0;
        history.Changed += _ => notifications++;
        MoveUndoHistory.PendingMove? pending = MoveUndoHistory.Capture([a, folder, conflict], destination);
        Check(pending is { Items.Count: 2 }, "A collision discarded independent reversible items.");
        File.Move(a, Path.Combine(destination, "file.txt"));
        Directory.Move(folder, Path.Combine(destination, "folder"));
        history.Complete(pending);
        Check(history.CanUndo(destination) && notifications == 1, "The moved items were not tracked on their destination folder.");
        MoveUndoHistory.Batch batch = history.Begin(destination)!;
        Check(batch.Items.Count == 2 && !history.CanUndo(destination), "An in-progress undo was still available.");
        foreach (MoveUndoHistory.Item item in batch.Items.ToArray())
        {
            if (Directory.Exists(item.DestinationPath)) Directory.Move(item.DestinationPath, item.OriginalPath);
            else File.Move(item.DestinationPath, item.OriginalPath);
            history.CompleteItem(batch, item);
        }
        history.End(batch);
        Check(!history.CanUndo(destination) && File.ReadAllText(a) == "original" &&
            File.ReadAllText(Path.Combine(folder, "nested.txt")) == "nested" &&
            File.ReadAllText(Path.Combine(destination, "conflict.txt")) == "keep this",
            "Undo did not restore the moved file and folder without touching the collision.");

        // A canceled operation may move only some inputs; record just those.
        string partialA = Path.Combine(source, "partial-a"), partialB = Path.Combine(source, "partial-b");
        File.WriteAllText(partialA, "a");
        File.WriteAllText(partialB, "b");
        pending = MoveUndoHistory.Capture([partialA, partialB], destination);
        File.Move(partialA, Path.Combine(destination, "partial-a"));
        history.Complete(pending);
        batch = history.Begin(destination)!;
        Check(batch.Items.Count == 1 && batch.Items[0].OriginalPath == partialA,
            "A partially canceled move recorded an item that stayed at the source.");
        history.End(batch);

        // Replaced paths must never be moved as if they were the original item.
        File.WriteAllText(partialA, "new original");
        Check(!history.CanUndo(destination), "Undo would overwrite a new item at the original path.");
        File.Delete(partialA);
        Check(history.CanUndo(destination), "Undo did not become available after the conflict was removed.");
        string replacement = Path.Combine(destination, "replacement");
        File.WriteAllText(replacement, "different item");
        File.Delete(Path.Combine(destination, "partial-a"));
        File.Move(replacement, Path.Combine(destination, "partial-a"));
        Check(!history.CanUndo(destination), "Undo confused a replacement with the moved item.");
    }

    internal static async Task RunViewTests(MainWindow window, ExplorerWorkspace workspace, string root, string source,
        string destination, string child)
    {
        ExplorerTab left = workspace.Panes[0];
        string file = Path.Combine(source, "alpha.txt");

        // A drop on a folder in the same view highlights the receiving folder.
        await window.HandlePathsDroppedAsync(left, new ExplorerDropRequest([file], child, true));
        EntryPreview target = left.Preview.AllEntries.Single(item => item.FullPath == child);
        Check(target.CanUndoMove && !File.Exists(file) && File.Exists(Path.Combine(child, "alpha.txt")),
            "A same-view drag did not record the destination folder.");
        await WaitUntil(() => HasPurpleName(left, child, "fileName"), "The destination folder name was not purple in details view.");
        left.SetTileView(true);
        await WaitUntil(() => HasPurpleName(left, child, "tileName"), "The destination folder name was not purple in tile view.");
        left.SetTileView(false);
        await window.UndoMovesAsync([child]);
        Check(File.Exists(file) && !File.Exists(Path.Combine(child, "alpha.txt")) &&
            !left.Preview.AllEntries.Single(item => item.FullPath == child).CanUndoMove,
            "Undo did not restore the same-view drag or clear its marker.");

        await window.SetSplitCountAsync(2);
        await WaitUntil(() => workspace.Panes[1].CurrentPath == source, "The split pane did not load.");
        ExplorerTab right = workspace.Panes[1];
        await left.NavigateAsync(root);
        await right.NavigateAsync(destination);

        // Dropping onto the right pane background still marks the folder when
        // that same destination is visible as a row in the left pane.
        await window.HandlePathsDroppedAsync(right, new ExplorerDropRequest([file], destination, true));
        target = left.Preview.AllEntries.Single(item => item.FullPath == destination);
        Check(target.CanUndoMove && File.Exists(Path.Combine(destination, "alpha.txt")),
            "A split-view background move was not shared with the other pane.");
        await window.UndoMovesAsync([destination]);
        Check(File.Exists(file) && !File.Exists(Path.Combine(destination, "alpha.txt")) &&
            !left.Preview.AllEntries.Single(item => item.FullPath == destination).CanUndoMove,
            "A split-view undo did not restore its source and clear the marker.");

        // A copy is not an undoable move and must not color the folder.
        await window.HandlePathsDroppedAsync(right, new ExplorerDropRequest([file], destination, false));
        Check(File.Exists(file) && File.Exists(Path.Combine(destination, "alpha.txt")) &&
            !left.Preview.AllEntries.Single(item => item.FullPath == destination).CanUndoMove,
            "A copied drop was incorrectly marked as an undoable move.");
        File.Delete(Path.Combine(destination, "alpha.txt"));

        await window.SetSplitCountAsync(1);
        await workspace.ActivePane.NavigateAsync(source);
        Dispatcher.UIThread.RunJobs();
    }

    // A filesystem watcher may replace the preview during the wait; identify
    // the actual realized row by path rather than retaining the old object.
    private static bool HasPurpleName(ExplorerTab tab, string path, string cssClass) =>
        tab.Preview.GetVisualDescendants().OfType<TextBlock>().Any(text =>
            text.DataContext is EntryPreview preview &&
            string.Equals(preview.FullPath, path, StringComparison.OrdinalIgnoreCase) && text.Classes.Contains(cssClass) &&
            text.Classes.Contains("moveUndo") && text.Foreground is ISolidColorBrush { Color: var color } &&
            color.R > color.G && color.B > color.G);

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
