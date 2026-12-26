using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NKExplorer.Core;

namespace NKExplorer.UI;

/// <summary>Tracks reversible drag moves by the folder that received them.</summary>
internal sealed class MoveUndoHistory
{
    private readonly Dictionary<string, List<Batch>> folders = new(StringComparer.OrdinalIgnoreCase);

    internal event Action<string>? Changed;

    /// <summary>
    /// Capture the intended paths before invoking the shell. A pre-existing
    /// destination may be merged or replaced by Explorer, so that individual
    /// item cannot be safely reversed by moving the resulting item back.
    /// </summary>
    internal static PendingMove? Capture(IReadOnlyList<string> sources, string target)
    {
        if (sources.Count == 0 || !Directory.Exists(target)) return null;
        var items = new List<PendingItem>(sources.Count);
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string source in sources)
        {
            string path = PathPolicy.Normalize(source);
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            string destination = Path.Combine(target, name);
            if (name.Length == 0 || PathPolicy.Parent(path) is null || duplicates.Contains(destination)) continue;
            if (!destinations.Add(destination))
            {
                // Multiple source parents can supply the same name. The shell
                // may merge or rename either one, so omit both from the undo.
                duplicates.Add(destination);
                items.RemoveAll(item => string.Equals(item.DestinationPath, destination, StringComparison.OrdinalIgnoreCase));
                continue;
            }
            if (Exists(destination) || !FileIdentity.TryRead(path, out FileIdentity identity)) continue;
            items.Add(new PendingItem(path, destination, identity));
        }
        return items.Count == 0 ? null : new PendingMove(target, items);
    }

    /// <summary>Only record items proven to have been moved, even after a partial cancellation.</summary>
    internal void Complete(PendingMove? pending)
    {
        if (pending is null) return;
        var items = new List<Item>();
        foreach (PendingItem item in pending.Items)
        {
            if (Exists(item.OriginalPath) || !FileIdentity.TryRead(item.DestinationPath, out FileIdentity current)) continue;
            // Same-volume moves preserve identity. A different identity could
            // be an unrelated item created after the transfer was cancelled.
            if (PathPolicy.SameVolume(item.OriginalPath, item.DestinationPath) && current != item.Identity) continue;
            items.Add(new Item(item.OriginalPath, item.DestinationPath, current));
        }
        if (items.Count == 0) return;
        if (!folders.TryGetValue(pending.Target, out List<Batch>? history))
            folders[pending.Target] = history = [];
        history.Add(new Batch(pending.Target, items));
        Changed?.Invoke(pending.Target);
    }

    internal bool CanUndo(string folder) => Latest(folder) is { Busy: false } batch && batch.Items.All(IsSafe);

    internal Batch? Begin(string folder)
    {
        Batch? batch = Latest(folder);
        if (batch is null || batch.Busy || !batch.Items.All(IsSafe)) return null;
        batch.Busy = true;
        Changed?.Invoke(folder);
        return batch;
    }

    internal static bool IsSafe(Item item) =>
        !Exists(item.OriginalPath) && PathPolicy.Parent(item.OriginalPath) is { } parent && Directory.Exists(parent) &&
        FileIdentity.TryRead(item.DestinationPath, out FileIdentity current) && current == item.Identity;

    /// <summary>Remove each successful reversal immediately so a partial undo can be retried.</summary>
    internal void CompleteItem(Batch batch, Item item)
    {
        batch.Items.Remove(item);
        if (batch.Items.Count == 0 && folders.TryGetValue(batch.Folder, out List<Batch>? history))
        {
            history.Remove(batch);
            if (history.Count == 0) folders.Remove(batch.Folder);
        }
        Changed?.Invoke(batch.Folder);
    }

    internal void End(Batch batch)
    {
        batch.Busy = false;
        Changed?.Invoke(batch.Folder);
    }

    private Batch? Latest(string folder) =>
        folders.TryGetValue(folder, out List<Batch>? history) && history.Count > 0 ? history[^1] : null;

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    internal sealed record PendingMove(string Target, List<PendingItem> Items);
    internal sealed record PendingItem(string OriginalPath, string DestinationPath, FileIdentity Identity);
    internal sealed record Item(string OriginalPath, string DestinationPath, FileIdentity Identity);
    internal sealed record Batch(string Folder, List<Item> Items)
    {
        internal bool Busy { get; set; }
    }

    /// <summary>Windows file IDs keep a replacement at the same path from being moved by mistake.</summary>
    internal readonly record struct FileIdentity(uint Volume, uint IndexHigh, uint IndexLow)
    {
        internal static bool TryRead(string path, out FileIdentity identity)
        {
            identity = default;
            string nativePath = PathPolicy.IsLongPath(path) ? PathPolicy.ToExtendedPath(path) : path;
            using SafeFileHandle handle = CreateFile(nativePath, 0, 0x1 | 0x2 | 0x4, IntPtr.Zero,
                3, 0x02000000, IntPtr.Zero); // OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out FileInformation info) ||
                (info.FileIndexHigh == 0 && info.FileIndexLow == 0)) return false;
            identity = new FileIdentity(info.VolumeSerialNumber, info.FileIndexHigh, info.FileIndexLow);
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        internal uint VolumeSerialNumber;
        internal uint FileSizeHigh;
        internal uint FileSizeLow;
        internal uint NumberOfLinks;
        internal uint FileIndexHigh;
        internal uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
}
