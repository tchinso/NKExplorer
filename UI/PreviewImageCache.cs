using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using NKExplorer.Core;
using NKExplorer.Media;

namespace NKExplorer.UI;

/// <summary>
/// Loads shell icons and thumbnails only for containers that are actually
/// displayed, keeps the decoded pixels bounded and drops late results after a
/// navigation or view change.
/// </summary>
internal sealed class PreviewImageCache : IDisposable
{
    public const double ListIconSize = 20;
    public const double TileIconSize = 112;

    // Keep a full 4K tile viewport so scrolling does not evict visible images.
    private const int MaximumImages = 512;
    private const int MaximumPending = 64;
    private const int MaximumMetadata = 4096;
    private const int MaximumRetired = 512;

    private readonly ThumbnailProvider thumbnails = new();
    private readonly MediaMetadataReader metadataReader = new();
    private readonly Dictionary<string, Bitmap> images = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> imageOrder = new();
    private readonly List<Bitmap> retired = [];
    private readonly Dictionary<string, (string Resolution, string Duration)> metadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> metadataOrder = new();
    private readonly HashSet<string> failedImages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> failedOrder = new();
    private readonly HashSet<string> pendingImages = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> pendingMetadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EntryPreview> deferred = new(StringComparer.OrdinalIgnoreCase);
    private readonly int listPixels;
    private readonly int tilePixels;
    private CancellationTokenSource cancellation = new();
    private DispatcherTimer? deferredTimer;
    private int generation;
    private bool tileView;
    private bool disposed;

    internal PreviewImageCache(double renderScale)
    {
        double scale = renderScale is > 0 and < 8 ? renderScale : 1;
        listPixels = Math.Clamp((int)Math.Round(ListIconSize * scale), 16, 64);
        tilePixels = Math.Clamp((int)Math.Round(TileIconSize * scale), 64, 512);
    }

    internal bool UsesThumbnails
    {
        get => tileView;
        set
        {
            if (tileView == value) return;
            tileView = value;
        }
    }

    internal void RequestIcon(EntryPreview preview)
    {
        if (disposed) return;
        FileEntry entry = preview.Entry;
        string key = ImageKey(entry);
        if (images.TryGetValue(key, out Bitmap? cached))
        {
            preview.ApplyIcon(cached);
            return;
        }
        if (failedImages.Contains(key) || pendingImages.Contains(key)) return;
        if (pendingImages.Count >= MaximumPending)
        {
            deferred[key] = preview;
            StartDeferredTimer();
            return;
        }

        pendingImages.Add(key);
        _ = LoadImageAsync(preview, entry, key, generation, cancellation.Token);
    }

    internal void RequestMetadata(EntryPreview preview)
    {
        if (disposed) return;
        string key = MetadataKey(preview.Entry);
        if (metadata.TryGetValue(key, out (string Resolution, string Duration) cached))
        {
            preview.ApplyMetadata(cached.Resolution, cached.Duration);
            return;
        }
        if (pendingMetadata.Contains(key) || pendingMetadata.Count >= MaximumPending || !MediaMetadataReader.IsSupported(preview.Entry.FullPath)) return;
        pendingMetadata.Add(key);
        _ = LoadMetadataAsync(preview, preview.Entry, key, generation, cancellation.Token);
    }

    /// <summary>Drops every cached image, for example after navigating to another folder.</summary>
    internal void Reset()
    {
        generation++;
        cancellation.Cancel();
        cancellation.Dispose();
        cancellation = new CancellationTokenSource();
        pendingImages.Clear();
        pendingMetadata.Clear();
        deferred.Clear();
        failedImages.Clear();
        failedOrder.Clear();
        metadata.Clear();
        metadataOrder.Clear();
        foreach (Bitmap bitmap in images.Values) Retire(bitmap);
        images.Clear();
        imageOrder.Clear();
        DisposeRetired();
    }

    private void Retire(Bitmap bitmap)
    {
        retired.Add(bitmap);
        if (retired.Count <= MaximumRetired) return;
        DisposeRetired();
    }

    private void DisposeRetired()
    {
        foreach (Bitmap bitmap in retired) bitmap.Dispose();
        retired.Clear();
    }

    private async Task LoadImageAsync(EntryPreview preview, FileEntry entry, string key, int requestGeneration, CancellationToken token)
    {
        System.Drawing.Bitmap? source = null;
        try
        {
            bool wantsThumbnail = tileView && !entry.IsDirectory && ThumbnailProvider.IsSupported(entry.FullPath);
            source = wantsThumbnail
                ? await thumbnails.GetAsync(entry.FullPath, tilePixels, token).ConfigureAwait(true)
                : await thumbnails.GetIconAsync(entry.FullPath, listPixels, token).ConfigureAwait(true);
            if (source is null && wantsThumbnail)
                source = await thumbnails.GetIconAsync(entry.FullPath, tilePixels, token).ConfigureAwait(true);

            if (disposed || requestGeneration != generation || token.IsCancellationRequested) return;
            if (source is null)
            {
                RememberFailure(key);
                return;
            }

            Bitmap converted;
            try
            {
                converted = ImageConversion.ToAvalonia(source);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException or ExternalException or InvalidOperationException)
            {
                RememberFailure(key);
                return;
            }

            if (disposed || requestGeneration != generation || token.IsCancellationRequested)
            {
                converted.Dispose();
                return;
            }

            images[key] = converted;
            imageOrder.Enqueue(key);
            while (imageOrder.Count > MaximumImages) EvictImage(imageOrder.Dequeue());
            preview.ApplyIcon(converted);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or ExternalException or InvalidOperationException)
        {
            if (!disposed && requestGeneration == generation) RememberFailure(key);
        }
        finally
        {
            source?.Dispose();
            if (!disposed && requestGeneration == generation)
            {
                pendingImages.Remove(key);
                DrainDeferred();
            }
        }
    }

    private async Task LoadMetadataAsync(EntryPreview preview, FileEntry entry, string key, int requestGeneration, CancellationToken token)
    {
        try
        {
            MediaMetadata? result = await metadataReader.ReadAsync(entry.FullPath, token).ConfigureAwait(true);
            if (disposed || requestGeneration != generation || token.IsCancellationRequested) return;
            var value = (Formatting.Resolution(result), result?.Duration is { } length ? Formatting.Duration(length) : string.Empty);
            RememberMetadata(key, value);
            preview.ApplyMetadata(value.Item1, value.Item2);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or ExternalException or InvalidOperationException)
        {
            if (!disposed && requestGeneration == generation)
            {
                RememberMetadata(key, (string.Empty, string.Empty));
                preview.ApplyMetadata(string.Empty, string.Empty);
            }
        }
        finally
        {
            if (!disposed && requestGeneration == generation) pendingMetadata.Remove(key);
        }
    }

    private void DrainDeferred()
    {
        if (deferred.Count == 0) return;
        foreach ((string key, EntryPreview preview) in deferred.ToArray())
        {
            if (pendingImages.Count >= MaximumPending) break;
            deferred.Remove(key);
            if (pendingImages.Add(key))
                _ = LoadImageAsync(preview, preview.Entry, key, generation, cancellation.Token);
        }
        if (deferred.Count == 0) StopDeferredTimer();
    }

    private void StartDeferredTimer()
    {
        if (deferredTimer is not null) return;
        deferredTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        deferredTimer.Tick += (_, _) => DrainDeferred();
        deferredTimer.Start();
    }

    private void StopDeferredTimer()
    {
        deferredTimer?.Stop();
        deferredTimer = null;
    }

    private void EvictImage(string key)
    {
        if (!images.Remove(key, out Bitmap? bitmap)) return;
        // A row may still be drawing this bitmap, so disposal waits for a later reset.
        Retire(bitmap);
    }

    private string ImageKey(FileEntry entry) =>
        $"{(tileView ? "t" : "l")}|{entry.FullPath}|{entry.LastWriteTime.UtcTicks}|{entry.Length}|{(tileView ? tilePixels : listPixels)}";

    private static string MetadataKey(FileEntry entry) => $"{entry.FullPath}|{entry.LastWriteTime.UtcTicks}|{entry.Length}";

    private void RememberMetadata(string key, (string Resolution, string Duration) value)
    {
        metadata[key] = value;
        metadataOrder.Enqueue(key);
        while (metadataOrder.Count > MaximumMetadata) metadata.Remove(metadataOrder.Dequeue());
    }

    private void RememberFailure(string key)
    {
        if (!failedImages.Add(key)) return;
        failedOrder.Enqueue(key);
        while (failedOrder.Count > MaximumMetadata) failedImages.Remove(failedOrder.Dequeue());
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopDeferredTimer();
        cancellation.Cancel();
        cancellation.Dispose();
        foreach (Bitmap bitmap in images.Values) bitmap.Dispose();
        images.Clear();
        DisposeRetired();
    }
}
