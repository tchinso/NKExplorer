using Avalonia.Media.Imaging;

namespace NKExplorer.UI;

/// <summary>
/// One window's decoded-icon and thumbnail storage, bounded by the bytes the
/// bitmaps actually occupy rather than by an image count. Entries are evicted
/// least-recently-used first; a bitmap still referenced by a visible control is
/// never disposed, only released from cache ownership.
/// </summary>
internal sealed class PreviewBitmapStore : IDisposable
{
    private readonly object syncRoot = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Entry> recency = [];
    private long budgetBytes;
    private long usedBytes;
    private bool disposed;

    internal PreviewBitmapStore(int sizeMegabytes = 256)
    {
        budgetBytes = Math.Clamp((long)sizeMegabytes, 32, 2048) * 1024 * 1024;
    }

    internal long BudgetBytes
    {
        get { lock (syncRoot) return budgetBytes; }
    }

    internal long UsedBytes
    {
        get { lock (syncRoot) return usedBytes; }
    }

    internal int Count
    {
        get { lock (syncRoot) return entries.Count; }
    }

    /// <summary>Changes the byte budget and immediately evicts entries over it.</summary>
    internal void SetBudget(int sizeMegabytes)
    {
        lock (syncRoot)
        {
            budgetBytes = Math.Clamp((long)sizeMegabytes, 32, 2048) * 1024 * 1024;
            TrimToBudget();
        }
    }

    internal bool TryGet(string key, out Bitmap? bitmap)
    {
        lock (syncRoot)
        {
            if (!disposed && entries.TryGetValue(key, out LinkedListNode<Entry>? node))
            {
                recency.Remove(node);
                recency.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }
            bitmap = null;
            return false;
        }
    }

    internal void Add(string key, Bitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        AddEntry(key, bitmap, ByteSize(bitmap));
    }

    /// <summary>Accounts for an entry by its byte cost; tests use this without a graphics platform.</summary>
    internal void AddEntry(string key, long bytes)
    {
        AddEntry(key, null, bytes);
    }

    private void AddEntry(string key, Bitmap? bitmap, long bytes)
    {
        lock (syncRoot)
        {
            if (disposed) return;
            if (entries.TryGetValue(key, out LinkedListNode<Entry>? existing))
            {
                usedBytes -= existing.Value.Bytes;
                recency.Remove(existing);
                entries.Remove(key);
            }

            var node = new LinkedListNode<Entry>(new Entry(key, bitmap, bytes));
            recency.AddFirst(node);
            entries[key] = node;
            usedBytes += bytes;
            // A single bitmap larger than the whole budget is not cached at all.
            TrimToBudget();
        }
    }

    internal void Clear()
    {
        lock (syncRoot)
        {
            entries.Clear();
            recency.Clear();
            usedBytes = 0;
        }
    }

    private void TrimToBudget()
    {
        while (usedBytes > budgetBytes && recency.Last is { } last)
        {
            recency.RemoveLast();
            entries.Remove(last.Value.Key);
            usedBytes -= last.Value.Bytes;
        }
    }

    private static long ByteSize(Bitmap bitmap) =>
        (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;

    public void Dispose()
    {
        lock (syncRoot)
        {
            if (disposed) return;
            disposed = true;
            entries.Clear();
            recency.Clear();
            usedBytes = 0;
        }
    }

    private sealed record Entry(string Key, Bitmap? Bitmap, long Bytes);
}
