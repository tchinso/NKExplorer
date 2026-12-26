using System.ComponentModel;
using Avalonia.Media;
using NKExplorer.Core;
using NKExplorer.Media;

namespace NKExplorer.UI;

/// <summary>
/// One displayed row or tile. Display strings, the category icon and shell
/// metadata are computed the first time a container reads them; only previews
/// that are actually materialized allocate those values.
/// </summary>
internal sealed class EntryPreview : INotifyPropertyChanged
{
    private readonly PreviewImageCache cache;
    private readonly long? folderSize;
    private readonly Func<string, bool>? canUndoRename;
    private readonly Func<string, bool>? canUndoMove;
    private Geometry? geometry;
    private IBrush? brush;
    // The cache owns the decoded bitmap; a row keeps only a weak reference so a
    // recycled row cannot keep every visited image alive past the cache limit.
    private WeakReference<IImage>? image;
    private bool isSelected;
    private bool isRecentFolder;
    private string? typeText;
    private string? sizeText;
    private string? modifiedText;
    private string resolution = string.Empty;
    private string duration = string.Empty;
    private int iconRequested;
    private int metadataRequested;

    internal EntryPreview(FileEntry entry, PreviewImageCache cache, long? folderSize = null,
        int generation = 0, int index = -1, bool recentFolder = false, bool deleted = false,
        Func<string, bool>? canUndoRename = null, Func<string, bool>? canUndoMove = null)
    {
        Entry = entry;
        this.cache = cache;
        this.folderSize = folderSize;
        Generation = generation;
        Index = index;
        isRecentFolder = recentFolder;
        IsDeleted = deleted;
        this.canUndoRename = canUndoRename;
        this.canUndoMove = canUndoMove;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public FileEntry Entry { get; }
    public string Name => Entry.Name;
    public string FullPath => Entry.FullPath;
    public bool IsDeleted { get; }
    /// <summary>Uses the same availability check as the rename-undo command.</summary>
    public bool CanUndoRename => !IsDeleted && canUndoRename?.Invoke(FullPath) == true;
    internal void RefreshRenameUndoAvailability() => Raise(nameof(CanUndoRename));
    public bool CanUndoMove => !IsDeleted && Entry.IsDirectory && canUndoMove?.Invoke(FullPath) == true;
    internal void RefreshMoveUndoAvailability() => Raise(nameof(CanUndoMove));
    internal int Generation { get; }
    internal int Index { get; }
    public string TypeText => typeText ??= Formatting.TypeName(Entry);
    public string SizeText => sizeText ??= Entry.IsDirectory
        ? folderSize is { } total ? Formatting.Size(total) : string.Empty
        : Formatting.Size(Entry.Length);
    public string ModifiedText => modifiedText ??= Entry.LastWriteTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public Geometry IconGeometry => geometry ??= EntryIcons.For(Entry.IsDirectory, Entry.Extension).Geometry;
    public IBrush IconBrush => brush ??= EntryIcons.For(Entry.IsDirectory, Entry.Extension).Brush;

    /// <summary>The shell icon or thumbnail; null while the category icon is shown.</summary>
    public IImage? Icon
    {
        get
        {
            if (TryGetIcon(out IImage? live)) return live;
            // Only a previously loaded bitmap whose weak reference was collected
            // may be requested again; an in-flight request must not be restarted
            // on every property read.
            if (image is not null)
            {
                image = null;
                Volatile.Write(ref iconRequested, 0);
            }
            if (Volatile.Read(ref iconRequested) == 0) RequestIcon();
            return TryGetIcon(out live) ? live : null;
        }
    }

    public bool HasIcon => TryGetIcon(out _);

    public string Resolution
    {
        get
        {
            if (Volatile.Read(ref metadataRequested) == 0) RequestMetadata();
            return resolution;
        }
    }

    public string Duration
    {
        get
        {
            if (Volatile.Read(ref metadataRequested) == 0) RequestMetadata();
            return duration;
        }
    }

    public string DetailText
    {
        get
        {
            string size = SizeText;
            string playback = Duration;
            if (playback.Length == 0) return size;
            return size.Length == 0 ? playback : playback + " · " + size;
        }
    }

    public bool HasDetail => DetailText.Length > 0;

    /// <summary>True when this directory is an exact entry of the recent-folder list.</summary>
    public bool IsRecentFolder
    {
        get => isRecentFolder;
        set
        {
            if (isRecentFolder == value) return;
            isRecentFolder = value;
            Raise(nameof(IsRecentFolder));
        }
    }

    /// <summary>Tile mode keeps its own selection so rows stay virtualized.</summary>
    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (isSelected == value) return;
            isSelected = value;
            Raise(nameof(IsSelected));
        }
    }

    internal void ApplyIcon(IImage? value)
    {
        if (ReferenceEquals(IconOrNull(), value)) return;
        image = value is null ? null : new WeakReference<IImage>(value);
        Raise(nameof(Icon));
        Raise(nameof(HasIcon));
    }

    internal void ApplyMetadata(MediaMetadata? value)
    {
        resolution = Formatting.Resolution(value);
        duration = value?.Duration is { } length ? Formatting.Duration(length) : string.Empty;
        Raise(nameof(Resolution));
        Raise(nameof(Duration));
        Raise(nameof(DetailText));
        Raise(nameof(HasDetail));
    }

    /// <summary>Forgets the loaded image so the next read requests one for the new view.</summary>
    internal void ResetIcon()
    {
        image = null;
        Volatile.Write(ref iconRequested, 0);
        Raise(nameof(Icon));
        Raise(nameof(HasIcon));
    }

    private IImage? IconOrNull() => TryGetIcon(out IImage? value) ? value : null;

    private bool TryGetIcon(out IImage? value)
    {
        if (image is not null && image.TryGetTarget(out value)) return true;
        value = null;
        return false;
    }

    private void RequestIcon()
    {
        if (Interlocked.Exchange(ref iconRequested, 1) != 0) return;
        cache.RequestIcon(this);
    }

    private void RequestMetadata()
    {
        if (Interlocked.Exchange(ref metadataRequested, 1) != 0) return;
        if (Entry.IsDirectory || !MediaMetadataReader.IsSupported(Entry.FullPath)) return;
        // The cache rejects a request when its wait queue is full; allow a later
        // property read to retry instead of leaving the row permanently pending.
        if (!cache.RequestMetadata(this)) Volatile.Write(ref metadataRequested, 0);
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Screen readers and UI automation report the file name for each row.</summary>
    public override string ToString() => Name;
}
