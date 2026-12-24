using Avalonia.Threading;
using NKExplorer.Core;
using NKExplorer.FileOperations;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

internal static class RecycleViewTests
{
    internal static async Task RunAsync(string sandbox)
    {
        string root = Path.Combine(sandbox, "recycle-view");
        string other = Path.Combine(sandbox, "recycle-view-other");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(other);
        string path = Path.Combine(root, "임시-삭제.txt");
        File.WriteAllText(path, "fixture");

        using var tab = new ExplorerTab(false, action => Dispatcher.UIThread.Post(action));
        await tab.NavigateAsync(root);
        FileEntry entry = tab.Preview.AllEntries.Single().Entry;
        File.Delete(path);
        await tab.RememberDeletedAsync(entry, new RecycleFileOperations.Token([0, 0]));
        Check(tab.Preview.AllEntries.Single().IsDeleted, "A recycled item did not remain as a deleted placeholder.");
        tab.SelectAll();
        Check(tab.CanUndoDeleteSelection && tab.SelectedLiveEntries().Count == 0,
            "A deleted placeholder was not selectable for undo or was exposed as a live file.");

        await tab.ReloadAsync();
        Check(tab.Preview.AllEntries.Single().IsDeleted, "A watcher-style reload cleared a deleted placeholder.");
        await tab.RefreshAsync();
        Check(tab.Preview.AllEntries.Count == 0, "Explicit refresh did not clear deleted placeholders.");

        File.WriteAllText(path, "fixture");
        await tab.ReloadAsync();
        entry = tab.Preview.AllEntries.Single().Entry;
        File.Delete(path);
        await tab.RememberDeletedAsync(entry, new RecycleFileOperations.Token([0, 0]));
        await tab.NavigateAsync(other);
        await tab.NavigateAsync(root);
        Check(tab.Preview.AllEntries.Count == 0, "A deleted placeholder survived leaving and re-entering its folder.");

        string childFolder = Path.Combine(root, "검색-하위폴더");
        Directory.CreateDirectory(childFolder);
        string childPath = Path.Combine(childFolder, "하위-삭제.txt");
        File.WriteAllText(childPath, "nested fixture");
        var childInfo = new FileInfo(childPath);
        var nestedEntry = new FileEntry(childInfo.Name, childPath, false, childInfo.Length,
            childInfo.LastWriteTimeUtc, childInfo.Attributes);
        await tab.ReloadAsync();
        File.Delete(childPath);
        await tab.RememberDeletedAsync(nestedEntry, new RecycleFileOperations.Token([0, 0]));
        Check(!tab.Preview.AllEntries.Any(preview => string.Equals(preview.FullPath, childPath, StringComparison.OrdinalIgnoreCase)),
            "A deleted recursive-search result leaked into the parent folder's normal listing.");
        await tab.RefreshAsync();
        Directory.Delete(childFolder);

        File.WriteAllText(path, "new item");
        await tab.ReloadAsync();
        tab.RememberRename(Path.Combine(root, "이전.txt"), path);
        tab.SelectAll();
        Check(tab.CanUndoRenameSelection && tab.SelectedRenamedEntries().Single().PreviousPath.EndsWith("이전.txt"),
            "The previous name was not available for the renamed selection.");
        tab.ForgetRename(path);
        Check(!tab.CanUndoRenameSelection, "A completed rename undo kept its previous-name entry.");

    }
}
