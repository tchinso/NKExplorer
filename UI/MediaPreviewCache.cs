using NKExplorer.Core;
using NKExplorer.Media;

namespace NKExplorer.UI;

/// <summary>Loads only requested previews and keeps the amount of decoded image data bounded.</summary>
internal sealed class MediaPreviewCache : IDisposable
{
    private const int ThumbnailSize = 112;
    // Keep at least one full 4K tile viewport to avoid repeatedly evicting
    // thumbnails that are still on screen while scrolling.
    private const int MaximumThumbnails = 512;
    private const int MaximumPendingRequests = 64;
    private const int MaximumMetadataEntries = 4096;
    private const string FolderIcon = "folder";
    private const string FileIcon = "file";
    private readonly ThumbnailProvider thumbnails = new();
    private readonly MediaMetadataReader metadataReader = new();
    private readonly Dictionary<string, (Bitmap Small, Bitmap Large)> images = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> imageOrder = new();
    private readonly Dictionary<string, MediaMetadata?> metadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> metadataOrder = new();
    private readonly HashSet<string> unavailableThumbnails = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> unavailableOrder = new();
    private readonly HashSet<string> pendingThumbnails = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> pendingMetadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action changed;
    private CancellationTokenSource cancellation = new();
    private int generation;
    private bool disposed;

    public MediaPreviewCache(Action changed)
    {
        this.changed = changed;
        SmallImages = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(20, 20) };
        LargeImages = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(ThumbnailSize, ThumbnailSize) };
        AddPlaceholder(FolderIcon, true);
        AddPlaceholder(FileIcon, false);
    }

    public ImageList SmallImages { get; }
    public ImageList LargeImages { get; }

    public string ImageKey(FileEntry entry)
    {
        if (entry.IsDirectory) return FolderIcon;
        if (!ThumbnailProvider.IsSupported(entry.FullPath)) return FileIcon;
        string key = CacheKey(entry);
        if (images.ContainsKey(key)) return key;
        if (!unavailableThumbnails.Contains(key) && pendingThumbnails.Count < MaximumPendingRequests && pendingThumbnails.Add(key))
            _ = LoadThumbnailAsync(entry.FullPath, key, generation, cancellation.Token);
        return FileIcon;
    }

    public MediaMetadata? Metadata(FileEntry entry)
    {
        if (entry.IsDirectory || !MediaMetadataReader.IsSupported(entry.FullPath)) return null;
        string key = CacheKey(entry);
        if (metadata.TryGetValue(key, out MediaMetadata? result)) return result;
        if (pendingMetadata.Count < MaximumPendingRequests && pendingMetadata.Add(key))
            _ = LoadMetadataAsync(entry.FullPath, key, generation, cancellation.Token);
        return null;
    }

    public void Reset()
    {
        generation++;
        cancellation.Cancel();
        cancellation.Dispose();
        cancellation = new CancellationTokenSource();
        pendingThumbnails.Clear();
        pendingMetadata.Clear();
        unavailableThumbnails.Clear();
        unavailableOrder.Clear();
        metadata.Clear();
        metadataOrder.Clear();
        foreach (string key in images.Keys.ToArray()) RemoveImage(key);
        imageOrder.Clear();
    }

    private async Task LoadThumbnailAsync(string path, string key, int requestGeneration, CancellationToken token)
    {
        Bitmap? source = null;
        try
        {
            source = await thumbnails.GetAsync(path, ThumbnailSize, token);
            if (disposed || requestGeneration != generation || token.IsCancellationRequested) return;
            if (source is null) RememberUnavailable(key);
            else
            {
                var small = FitPreview(source, SmallImages.ImageSize);
                var large = FitPreview(source, LargeImages.ImageSize);
                try
                {
                    SmallImages.Images.Add(key, small);
                    LargeImages.Images.Add(key, large);
                    images.Add(key, (small, large));
                    imageOrder.Enqueue(key);
                    while (imageOrder.Count > MaximumThumbnails) RemoveImage(imageOrder.Dequeue());
                }
                catch
                {
                    SmallImages.Images.RemoveByKey(key);
                    LargeImages.Images.RemoveByKey(key);
                    small.Dispose();
                    large.Dispose();
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            if (!disposed && requestGeneration == generation) RememberUnavailable(key);
        }
        finally
        {
            source?.Dispose();
            if (!disposed && requestGeneration == generation)
            {
                pendingThumbnails.Remove(key);
                changed();
            }
        }
    }

    private async Task LoadMetadataAsync(string path, string key, int requestGeneration, CancellationToken token)
    {
        try
        {
            MediaMetadata? result = await metadataReader.ReadAsync(path, token);
            if (disposed || requestGeneration != generation || token.IsCancellationRequested) return;
            RememberMetadata(key, result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            if (!disposed && requestGeneration == generation) RememberMetadata(key, null);
        }
        finally
        {
            if (!disposed && requestGeneration == generation)
            {
                pendingMetadata.Remove(key);
                changed();
            }
        }
    }

    private static string CacheKey(FileEntry entry) => $"{entry.FullPath}|{entry.LastWriteTime.UtcTicks}|{entry.Length}";

    private void RememberMetadata(string key, MediaMetadata? value)
    {
        metadata[key] = value;
        metadataOrder.Enqueue(key);
        while (metadataOrder.Count > MaximumMetadataEntries) metadata.Remove(metadataOrder.Dequeue());
    }

    private void RememberUnavailable(string key)
    {
        if (!unavailableThumbnails.Add(key)) return;
        unavailableOrder.Enqueue(key);
        while (unavailableOrder.Count > MaximumMetadataEntries) unavailableThumbnails.Remove(unavailableOrder.Dequeue());
    }

    private static Bitmap FitPreview(Image source, Size bounds)
    {
        var result = new Bitmap(bounds.Width, bounds.Height);
        using Graphics graphics = Graphics.FromImage(result);
        graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
        double scale = Math.Min((double)bounds.Width / source.Width, (double)bounds.Height / source.Height);
        int width = Math.Max(1, (int)Math.Round(source.Width * scale));
        int height = Math.Max(1, (int)Math.Round(source.Height * scale));
        graphics.DrawImage(source, (bounds.Width - width) / 2, (bounds.Height - height) / 2, width, height);
        return result;
    }

    private void RemoveImage(string key)
    {
        SmallImages.Images.RemoveByKey(key);
        LargeImages.Images.RemoveByKey(key);
        if (images.Remove(key, out var pair)) { pair.Small.Dispose(); pair.Large.Dispose(); }
    }

    private void AddPlaceholder(string key, bool folder)
    {
        var small = DrawPlaceholder(SmallImages.ImageSize.Width, folder);
        var large = DrawPlaceholder(LargeImages.ImageSize.Width, folder);
        SmallImages.Images.Add(key, small);
        LargeImages.Images.Add(key, large);
        // Placeholders are retained until the image lists themselves are disposed.
        placeholders.Add(small);
        placeholders.Add(large);
    }

    private readonly List<Bitmap> placeholders = [];

    private static Bitmap DrawPlaceholder(int size, bool folder)
    {
        var bitmap = new Bitmap(size, size);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        if (folder)
        {
            using var brush = new SolidBrush(Color.FromArgb(225, 178, 75));
            graphics.FillRectangle(brush, size * .09f, size * .30f, size * .82f, size * .49f);
            graphics.FillRectangle(brush, size * .09f, size * .22f, size * .35f, size * .15f);
        }
        else
        {
            using var brush = new SolidBrush(Color.FromArgb(160, 170, 183));
            graphics.FillRectangle(brush, size * .25f, size * .12f, size * .50f, size * .76f);
            using var line = new Pen(Color.White, Math.Max(1, size / 35f));
            for (int i = 0; i < 3; i++) graphics.DrawLine(line, size * .34f, size * (.36f + .13f * i), size * .66f, size * (.36f + .13f * i));
        }
        return bitmap;
    }

    public void Dispose()
    {
        if (disposed) return;
        Reset();
        disposed = true;
        cancellation.Cancel();
        cancellation.Dispose();
        SmallImages.Dispose();
        LargeImages.Dispose();
        foreach (Bitmap bitmap in placeholders) bitmap.Dispose();
    }
}
