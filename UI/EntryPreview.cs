using System.ComponentModel;
using Avalonia.Media;
using NKExplorer.Core;
using NKExplorer.Media;

namespace NKExplorer.UI;

/// <summary>
/// One displayed row or tile. Icons, resolution and duration are requested the
/// first time a container reads them, so only visible items are loaded.
/// </summary>
internal sealed class EntryPreview : INotifyPropertyChanged
{
    private readonly PreviewImageCache cache;
    private readonly Geometry geometry;
    private readonly IBrush brush;
    // The cache owns the decoded bitmap; a row keeps only a weak reference so a
    // recycled row cannot keep every visited image alive past the cache limit.
    private WeakReference<IImage>? image;
    private bool isSelected;
    private bool isRecentFolder;
    private string resolution = string.Empty;
    private string duration = string.Empty;
    private int iconRequested;
    private int metadataRequested;

    internal EntryPreview(FileEntry entry, PreviewImageCache cache, long? folderSize = null)
    {
        Entry = entry;
        this.cache = cache;
        (geometry, brush) = EntryIcons.For(entry.IsDirectory, entry.Extension);
        TypeText = Formatting.TypeName(entry);
        SizeText = entry.IsDirectory
            ? folderSize is { } total ? Formatting.Size(total) : string.Empty
            : Formatting.Size(entry.Length);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public FileEntry Entry { get; }
    public string Name => Entry.Name;
    public string FullPath => Entry.FullPath;
    public string TypeText { get; }
    public string SizeText { get; }
    public string ModifiedText => Entry.LastWriteTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public Geometry IconGeometry => geometry;
    public IBrush IconBrush => brush;

    /// <summary>The shell icon or thumbnail; null while the category icon is shown.</summary>
    public IImage? Icon
    {
        get
        {
            if (TryGetIcon(out IImage? live)) return live;
            if (Volatile.Read(ref iconRequested) != 0)
            {
                // The cached bitmap may have been evicted and collected after this
                // row requested it. Drop the stale reference and request it again.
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
            string[] parts = { Entry.IsDirectory ? SizeText : string.Empty, Resolution, Duration };
            return string.Join(" · ", parts.Where(part => part.Length > 0));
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
        cache.RequestMetadata(this);
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Screen readers and UI automation report the file name for each row.</summary>
    public override string ToString() => Name;
}
