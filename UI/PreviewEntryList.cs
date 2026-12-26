using System.Collections;
using NKExplorer.Core;

namespace NKExplorer.UI;

/// <summary>
/// Read-only, lazily materialized view over one sorted FileEntry list. Only
/// previews that a realized container (or an explicit operation) asks for are
/// created; pages of 256 slots are allocated on first use. Every preview
/// remembers its generation and index so stale click targets are rejected
/// without scanning the whole list.
/// </summary>
internal sealed class PreviewEntryList : IList<EntryPreview>, IReadOnlyList<EntryPreview>, IList
{
    private const int PageSize = 256;
    private readonly IReadOnlyList<FileEntry> entries;
    private readonly PreviewImageCache cache;
    private readonly Func<string, long?>? folderSize;
    private readonly Func<string, bool>? isRecentFolder;
    private readonly Func<string, bool>? isDeleted;
    private readonly Func<string, bool>? canUndoRename;
    private readonly Func<string, bool>? canUndoMove;
    private readonly int generation;
    private readonly EntryPreview?[][] pages;
    private int createdCount;

    internal PreviewEntryList(IReadOnlyList<FileEntry> entries, PreviewImageCache cache,
        Func<string, long?>? folderSize, Func<string, bool>? isRecentFolder, int generation,
        Func<string, bool>? isDeleted = null, Func<string, bool>? canUndoRename = null,
        Func<string, bool>? canUndoMove = null)
    {
        this.entries = entries ?? throw new ArgumentNullException(nameof(entries));
        this.cache = cache ?? throw new ArgumentNullException(nameof(cache));
        this.folderSize = folderSize;
        this.isRecentFolder = isRecentFolder;
        this.isDeleted = isDeleted;
        this.canUndoRename = canUndoRename;
        this.canUndoMove = canUndoMove;
        this.generation = generation;
        pages = new EntryPreview?[(entries.Count + PageSize - 1) / PageSize][];
    }

    internal int CreatedCount => createdCount;
    internal int Generation => generation;
    public int Count => entries.Count;
    public bool IsReadOnly => true;

    public EntryPreview this[int index]
    {
        get
        {
            if ((uint)index >= (uint)entries.Count) throw new ArgumentOutOfRangeException(nameof(index));
            return GetOrCreate(index);
        }
        set => throw new NotSupportedException();
    }

    private EntryPreview GetOrCreate(int index)
    {
        int pageIndex = index / PageSize;
        EntryPreview?[]? page = pages[pageIndex];
        if (page is null)
        {
            page = new EntryPreview?[PageSize];
            pages[pageIndex] = page;
        }
        EntryPreview? preview = page[index % PageSize];
        if (preview is not null) return preview;
        FileEntry entry = entries[index];
        preview = new EntryPreview(entry, cache,
            entry.IsDirectory ? folderSize?.Invoke(entry.FullPath) : null,
            generation, index,
            entry.IsDirectory && isRecentFolder?.Invoke(entry.FullPath) == true,
            isDeleted?.Invoke(entry.FullPath) == true, canUndoRename, canUndoMove);
        page[index % PageSize] = preview;
        createdCount++;
        return preview;
    }

    /// <summary>Only previews that have already been materialized.</summary>
    internal IEnumerable<EntryPreview> CreatedPreviews
    {
        get
        {
            foreach (EntryPreview?[]? page in pages)
            {
                if (page is null) continue;
                foreach (EntryPreview? preview in page)
                    if (preview is not null) yield return preview;
            }
        }
    }

    /// <summary>Finds raw index positions for selected paths without inventing previews.</summary>
    internal IEnumerable<int> FindIndexes(ISet<string> paths)
    {
        for (int index = 0; index < entries.Count; index++)
            if (paths.Contains(entries[index].FullPath)) yield return index;
    }

    public bool Contains(EntryPreview item) =>
        item is not null && item.Generation == generation && item.Index >= 0 && item.Index < entries.Count &&
        ReferenceEquals(this[item.Index], item);

    public int IndexOf(EntryPreview item) => Contains(item) ? item.Index : -1;

    public void CopyTo(EntryPreview[] array, int arrayIndex)
    {
        ArgumentNullException.ThrowIfNull(array);
        if (arrayIndex < 0 || arrayIndex + Count > array.Length) throw new ArgumentOutOfRangeException(nameof(arrayIndex));
        for (int index = 0; index < entries.Count; index++) array[arrayIndex + index] = this[index];
    }

    public IEnumerator<EntryPreview> GetEnumerator()
    {
        for (int index = 0; index < entries.Count; index++) yield return GetOrCreate(index);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // Non-generic IList is what Avalonia's virtualizing ItemsSourceView recognizes;
    // without it the control would wrap and enumerate the whole collection.
    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException();
    }
    bool IList.IsFixedSize => true;
    bool IList.IsReadOnly => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;
    int IList.Add(object? value) => throw new NotSupportedException();
    bool IList.Contains(object? value) => value is EntryPreview preview && Contains(preview);
    int IList.IndexOf(object? value) => value is EntryPreview preview ? IndexOf(preview) : -1;
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void ICollection.CopyTo(Array array, int index)
    {
        ArgumentNullException.ThrowIfNull(array);
        for (int offset = 0; offset < entries.Count; offset++) array.SetValue(this[offset], index + offset);
    }
    public void Add(EntryPreview item) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public void Insert(int index, EntryPreview item) => throw new NotSupportedException();
    public bool Remove(EntryPreview item) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
}

/// <summary>
/// Read-only lazy list of tile rows. Only rows that a virtualized ItemsControl
/// asks for are created, and repeated reads of the same row return the same
/// instance. One adapter is installed per layout instead of thousands of row
/// objects.
/// </summary>
internal sealed class TileRowList : IList, IReadOnlyList<IReadOnlyList<EntryPreview>>
{
    private readonly IReadOnlyList<EntryPreview> source;
    private readonly int perRow;
    private TileRowView?[] rows;

    internal TileRowList(IReadOnlyList<EntryPreview> source, int perRow)
    {
        this.source = source;
        this.perRow = Math.Max(1, perRow);
        rows = new TileRowView?[(source.Count + this.perRow - 1) / this.perRow];
    }

    public int Count => rows.Length;
    public bool IsReadOnly => true;
    public bool IsFixedSize => true;
    public bool IsSynchronized => false;
    public object SyncRoot => this;
    internal int PerRow => perRow;
    internal bool Matches(IReadOnlyList<EntryPreview> candidate, int rowWidth) =>
        ReferenceEquals(source, candidate) && perRow == rowWidth;

    public IReadOnlyList<EntryPreview> this[int index]
    {
        get
        {
            if ((uint)index >= (uint)rows.Length) throw new ArgumentOutOfRangeException(nameof(index));
            return rows[index] ??= new TileRowView(source, index * perRow,
                Math.Min(perRow, source.Count - index * perRow));
        }
        set => throw new NotSupportedException();
    }

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException();
    }

    public IEnumerator<IReadOnlyList<EntryPreview>> GetEnumerator()
    {
        for (int index = 0; index < rows.Length; index++) yield return this[index];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public bool Contains(object? value) => value is IReadOnlyList<EntryPreview> row && IndexOf(row) >= 0;
    int IList.IndexOf(object? value) => value is IReadOnlyList<EntryPreview> row ? IndexOf(row) : -1;
    public int IndexOf(IReadOnlyList<EntryPreview> row)
    {
        for (int index = 0; index < rows.Length; index++)
            if (ReferenceEquals(this[index], row)) return index;
        return -1;
    }
    public void CopyTo(Array array, int index)
    {
        ArgumentNullException.ThrowIfNull(array);
        for (int offset = 0; offset < rows.Length; offset++) array.SetValue(this[offset], index + offset);
    }
    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void IList.RemoveAt(int index) => throw new NotSupportedException();
}
