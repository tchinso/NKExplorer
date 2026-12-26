using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Forms = System.Windows.Forms;

namespace NKExplorer.UI;

/// <summary>Windows Explorer compatible file clipboard backed by the WinForms OLE clipboard.</summary>
internal static class WindowsClipboard
{
    public static void CopyFiles(IEnumerable<string> paths, bool cut)
    {
        Forms.DataObject? data = CreateFileData(paths, cut);
        if (data is not null) Forms.Clipboard.SetDataObject(data, true);
    }

    internal static Forms.DataObject? CreateFileData(IEnumerable<string> paths, bool cut)
    {
        var files = new System.Collections.Specialized.StringCollection();
        foreach (string path in paths) files.Add(path);
        if (files.Count == 0) return null;
        var data = new Forms.DataObject();
        data.SetFileDropList(files);
        data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(cut ? 2 : 1)));
        return data;
    }

    public static void SetText(string text) => Forms.Clipboard.SetText(text);

    public static uint SequenceNumber() => Native.GetClipboardSequenceNumber();

    public static bool TryReadFileDrop(out string[] paths, out bool move) =>
        TryReadFileDrop(Forms.Clipboard.GetDataObject(), out paths, out move);

    internal static bool TryReadFileDrop(Forms.IDataObject? data, out string[] paths, out bool move)
    {
        paths = [];
        move = false;
        if (data is null ||
            !data.GetDataPresent(Forms.DataFormats.FileDrop) ||
            data.GetData(Forms.DataFormats.FileDrop) is not string[] files || files.Length == 0)
            return false;
        paths = files;
        byte[]? effect = data.GetData("Preferred DropEffect") switch
        {
            MemoryStream stream => stream.ToArray(),
            byte[] bytes => bytes,
            _ => null
        };
        move = effect is { Length: >= 4 } && (BitConverter.ToInt32(effect, 0) & 2) != 0;
        return true;
    }

    public static void Clear()
    {
        try { Forms.Clipboard.Clear(); }
        catch (ExternalException) { }
    }

    /// <summary>Builds the drag payload from local paths so Explorer receives a normal file drag.</summary>
    public static async Task<IDataTransfer?> BuildFileTransferAsync(Window owner, IReadOnlyList<string> paths)
    {
        IStorageProvider storage = owner.StorageProvider;
        var transfer = new DataTransfer();
        foreach (string path in paths)
        {
            IStorageItem? item = Directory.Exists(path)
                ? await storage.TryGetFolderFromPathAsync(path)
                : await storage.TryGetFileFromPathAsync(path);
            if (item is null) continue;
            transfer.Add(DataTransferItem.CreateFile(item));
        }
        return transfer.Items.Count == 0 ? null : transfer;
    }

    private static class Native
    {
        [DllImport("user32.dll")]
        internal static extern uint GetClipboardSequenceNumber();
    }
}
