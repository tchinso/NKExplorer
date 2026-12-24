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
    private IImage? image;
    private bool isSelected;
    private string resolution = string.Empty;
    private string duration = string.Empty;
    private int iconRequested;
    private int metadataRequested;

    internal EntryPreview(FileEntry entry, PreviewImageCache cache)
    {
        Entry = entry;
        this.cache = cache;
        (geometry, brush) = EntryIcons.For(entry.IsDirectory, entry.Extension);
        TypeText = Formatting.TypeName(entry);
        SizeText = entry.IsDirectory ? string.Empty : Formatting.Size(entry.Length);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public FileEntry Entry { get; }
    public string Name => Entry.Name;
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
            if (Volatile.Read(ref iconRequested) == 0) RequestIcon();
            return image;
        }
    }

    public bool HasIcon => image is not null;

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
            string value = string.Join(" · ", new[] { Resolution, Duration }.Where(part => part.Length > 0));
            return value;
        }
    }

    public bool HasDetail => DetailText.Length > 0;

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
        if (ReferenceEquals(image, value)) return;
        image = value;
        Raise(nameof(Icon));
        Raise(nameof(HasIcon));
    }

    internal void ApplyMetadata(string? width, string? length)
    {
        resolution = width ?? string.Empty;
        duration = length ?? string.Empty;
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
