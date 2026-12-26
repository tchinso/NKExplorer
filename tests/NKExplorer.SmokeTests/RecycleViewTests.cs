using Avalonia.Threading;
using System.Runtime.InteropServices;
using NKExplorer.Core;
using NKExplorer.FileOperations;
using NKExplorer.Shell;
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
        string recycledPath = Path.Combine(sandbox, "mock-recycled-file");
        File.WriteAllText(recycledPath, "recycled fixture");
        File.WriteAllText(path, "fixture");

        using var tab = new ExplorerTab(false, action => Dispatcher.UIThread.Post(action));
        await tab.NavigateAsync(root);
        FileEntry entry = tab.Preview.AllEntries.Single().Entry;
        File.Delete(path);
        Check(NativeShell.SHParseDisplayName(recycledPath, IntPtr.Zero, out IntPtr pidl, 0, out _) >= 0 && pidl != IntPtr.Zero,
            "The synthetic recycled item could not be parsed by the Windows shell.");
        RecycleFileOperations.Token? recycledToken;
        try { recycledToken = RecycleFileOperations.TokenFromPidl(pidl); }
        finally { Marshal.FreeCoTaskMem(pidl); }
        Check(recycledToken is not null && recycledToken.IsAvailable &&
            string.Equals(recycledToken.RecycledPath, recycledPath, StringComparison.OrdinalIgnoreCase),
            "The item PIDL did not preserve its available filesystem path.");
        await tab.RememberDeletedAsync(entry, recycledToken);
        Check(tab.Preview.AllEntries.Single().IsDeleted, "A recycled item did not remain as a deleted placeholder.");
        tab.SelectAll();
        Check(tab.CanUndoDeleteSelection && tab.SelectedLiveEntries().Count == 0,
            "A deleted placeholder was not selectable for undo or was exposed as a live file.");

        File.Delete(recycledPath);
        Check(!tab.CanUndoDeleteSelection && tab.SelectedDeletedEntries().Count == 0,
            "Delete undo remained available after the recycled item disappeared.");
        File.WriteAllText(recycledPath, "recycled fixture");
        Check(tab.CanUndoDeleteSelection, "Delete undo did not return when the recycled item was available.");
        Check(new RecycleFileOperations.Token([0, 0]).IsAvailable,
            "A virtual shell item without a filesystem path was incorrectly treated as unavailable.");
        string recycledFolder = Path.Combine(sandbox, "mock-recycled-folder");
        Directory.CreateDirectory(recycledFolder);
        var folderToken = new RecycleFileOperations.Token([0, 0], recycledFolder);
        Check(folderToken.IsAvailable, "An existing recycled folder was treated as unavailable.");
        Directory.Delete(recycledFolder);
        Check(!folderToken.IsAvailable, "A removed recycled folder was treated as available.");

        File.WriteAllText(path, "replacement");
        Check(!tab.CanUndoDeleteSelection && tab.SelectedDeletedEntries().Count == 0,
            "Delete undo remained available when its original name was occupied.");
        File.Delete(path);
        Check(tab.CanUndoDeleteSelection, "Delete undo did not return when the conflict was removed.");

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
        EntryPreview renamedPreview = tab.Preview.AllEntries.Single();
        int renameNotifications = 0;
        renamedPreview.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(EntryPreview.CanUndoRename)) renameNotifications++;
        };
        Check(!renamedPreview.CanUndoRename, "An unchanged item was marked as rename-undoable.");
        tab.RememberRename(Path.Combine(root, "이전.txt"), path);
        tab.SelectAll();
        Check(renamedPreview.CanUndoRename && renameNotifications > 0 && tab.CanUndoRenameSelection &&
            tab.SelectedRenamedEntries().Single().PreviousPath.EndsWith("이전.txt"),
            "The previous name was not available for the renamed selection.");
        string previousPath = Path.Combine(root, "이전.txt");
        File.WriteAllText(previousPath, "conflict");
        Check(!renamedPreview.CanUndoRename && !tab.CanUndoRenameSelection && tab.SelectedRenamedEntries().Count == 0,
            "Rename undo remained available when the old name was occupied.");
        File.Delete(previousPath);
        Check(renamedPreview.CanUndoRename && tab.CanUndoRenameSelection, "Rename undo did not return when the conflict was removed.");
        tab.RememberRename(path.ToUpperInvariant(), path);
        Check(tab.CanUndoRenameSelection, "A case-only rename could not be undone.");
        tab.ForgetRename(path);
        Check(!renamedPreview.CanUndoRename && !tab.CanUndoRenameSelection, "A completed rename undo kept its previous-name entry.");

        string secondPath = Path.Combine(root, "second.txt");
        File.WriteAllText(secondPath, "second");
        await tab.ReloadAsync();
        tab.RememberRename(previousPath, path);
        tab.RememberRename(Path.Combine(root, "second-old.txt"), secondPath);
        tab.SelectAll();
        File.WriteAllText(previousPath, "conflict");
        Check(tab.CanUndoRenameSelection && tab.SelectedRenamedEntries().Count == 1 &&
            tab.SelectedRenamedEntries()[0].Entry.FullPath == secondPath,
            "A mixed selection did not retain only rename operations that can succeed.");

        await RenameDialogTests.RunAsync(sandbox);
    }
}
