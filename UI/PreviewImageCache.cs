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

    private readonly ThumbnailProvider thumbnails = new();
    private readonly MediaMetadataReader metadataReader = new();
    private readonly Dictionary<string, Bitmap> images = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> imageOrder = new();
    private readonly Dictionary<string, MediaMetadata?> metadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> metadataOrder = new();
    private readonly Dictionary<string, Task<MediaMetadata?>> metadataRequests = new(StringComparer.OrdinalIgnoreCase);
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
        if (metadata.TryGetValue(key, out MediaMetadata? cached))
        {
            preview.ApplyMetadata(cached);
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
        // Published Avalonia bitmaps are owned by their live references (the
        // displayed Image.Source and the row's weak reference). Dropping them from
        // the cache must not dispose pixels a control may still be drawing.
        images.Clear();
        imageOrder.Clear();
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
            MediaMetadata? result = await GetMetadataAsync(entry, key, token).ConfigureAwait(true);
            if (disposed || requestGeneration != generation || token.IsCancellationRequested) return;
            RememberMetadata(key, result);
            preview.ApplyMetadata(result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or ExternalException or InvalidOperationException)
        {
            if (!disposed && requestGeneration == generation)
            {
                RememberMetadata(key, null);
                preview.ApplyMetadata(null);
            }
        }
        finally
        {
            if (!disposed && requestGeneration == generation) pendingMetadata.Remove(key);
        }
    }

    /// <summary>
    /// Collects metadata for every supported file of an explicit media-column
    /// sort. Results are kept for this request even if the bounded display cache
    /// evicts the same entries later. The caller awaits this on the UI thread.
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, MediaSortKey>> ReadSortKeysAsync(
        IReadOnlyList<FileEntry> entries, CancellationToken cancellationToken)
    {
        var keys = new Dictionary<string, MediaSortKey>(StringComparer.OrdinalIgnoreCase);
        int requestGeneration = generation;
        var pending = new List<(FileEntry Entry, string Key)>();
        foreach (FileEntry entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.IsDirectory || !MediaMetadataReader.IsSupported(entry.FullPath)) continue;
            string key = MetadataKey(entry);
            if (metadata.TryGetValue(key, out MediaMetadata? cached))
            {
                keys[entry.FullPath] = ToSortKey(cached);
                continue;
            }
            pending.Add((entry, key));
        }

        // Bounded batches keep the metadata queue and the UI alive; the reader
        // itself limits concurrent shell property requests.
        const int batchSize = 256;
        for (int start = 0; start < pending.Count; start += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(batchSize, pending.Count - start);
            var tasks = new Task<MediaMetadata?>[count];
            for (int index = 0; index < count; index++)
            {
                (FileEntry entry, string key) = pending[start + index];
                tasks[index] = LoadMetadataForSortAsync(entry, key, cancellationToken);
            }

            MediaMetadata?[] results = await Task.WhenAll(tasks).ConfigureAwait(true);
            if (disposed || requestGeneration != generation || cancellationToken.IsCancellationRequested) break;
            for (int index = 0; index < count; index++)
            {
                (FileEntry entry, string key) = pending[start + index];
                MediaMetadata? result = results[index];
                keys[entry.FullPath] = ToSortKey(result);
                RememberMetadata(key, result);
            }
        }
        return keys;
    }

    private async Task<MediaMetadata?> LoadMetadataForSortAsync(FileEntry entry, string key, CancellationToken token)
    {
        try
        {
            return await GetMetadataAsync(entry, key, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // One unreadable file must not abandon the whole column sort.
            return null;
        }
    }

    /// <summary>Shares one in-flight property read per path and lets each waiter cancel independently.</summary>
    private Task<MediaMetadata?> GetMetadataAsync(FileEntry entry, string key, CancellationToken token)
    {
        Task<MediaMetadata?> task;
        lock (metadataRequests)
        {
            if (!metadataRequests.TryGetValue(key, out task!))
            {
                task = metadataReader.ReadAsync(entry.FullPath, CancellationToken.None);
                metadataRequests[key] = task;
                _ = task.ContinueWith(completed =>
                {
                    _ = completed.Exception;
                    lock (metadataRequests) metadataRequests.Remove(key);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        return token.CanBeCanceled ? task.WaitAsync(token) : task;
    }

    private static MediaSortKey ToSortKey(MediaMetadata? value) =>
        value is null ? default : new MediaSortKey(value.Width, value.Height, value.Duration?.Ticks);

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
        // Release cache ownership only; a realized row may still be drawing it.
        images.Remove(key);
    }

    private string ImageKey(FileEntry entry) =>
        $"{(tileView ? "t" : "l")}|{entry.FullPath}|{entry.LastWriteTime.UtcTicks}|{entry.Length}|{(tileView ? tilePixels : listPixels)}";

    private static string MetadataKey(FileEntry entry) => $"{entry.FullPath}|{entry.LastWriteTime.UtcTicks}|{entry.Length}";

    private void RememberMetadata(string key, MediaMetadata? value)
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
        images.Clear();
        imageOrder.Clear();
        metadata.Clear();
        metadataOrder.Clear();
        lock (metadataRequests) metadataRequests.Clear();
        failedImages.Clear();
        failedOrder.Clear();
        pendingImages.Clear();
        pendingMetadata.Clear();
        deferred.Clear();
    }
}
