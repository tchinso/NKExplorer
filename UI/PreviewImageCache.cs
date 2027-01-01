using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using NKExplorer.Core;
using NKExplorer.Diagnostics;
using NKExplorer.Media;

namespace NKExplorer.UI;

/// <summary>
/// Loads shell icons and thumbnails only for containers that are actually
/// displayed, keeps the decoded pixels bounded and drops late results after a
/// navigation or view change.
/// </summary>
internal sealed class PreviewImageCache : IDisposable
{
    /// <summary>Benchmarks disable real shell extraction while keeping the cache and conversion logic intact.</summary>
    internal static bool ShellRequestsDisabledForTests { get; set; }

    public const double ListIconSize = 20;
    public const double TileIconSize = 112;

    // Keep a full 4K tile viewport so scrolling does not evict visible images.
    private const int MaximumPending = 64;
    private const int MaximumMetadata = 4096;

    private readonly ThumbnailProvider thumbnails = new();
    private readonly MediaMetadataReader metadataReader = new();
    private readonly PreviewBitmapStore imageStore;
    private readonly bool ownsStore;
    private readonly Dictionary<string, MediaMetadata?> metadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> metadataOrder = new();
    private readonly Dictionary<string, Task<MediaMetadata?>> metadataRequests = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> failedImages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> failedOrder = new();
    private readonly HashSet<string> pendingImages = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> pendingMetadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> deferred = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> deferredOrder = new();
    private readonly Dictionary<string, List<EntryPreview>> imageWaiters = new(StringComparer.OrdinalIgnoreCase);
    private readonly int listPixels;
    private readonly double renderScale;
    private int tilePixels;
    private CancellationTokenSource cancellation = new();
    private DispatcherTimer? deferredTimer;
    private int generation;
    private int imageGeneration;
    private bool tileView;
    private bool disposed;

    internal PreviewImageCache(double renderScale)
        : this(renderScale, null)
    {
    }

    internal PreviewImageCache(double renderScale, PreviewBitmapStore? sharedStore)
    {
        this.renderScale = renderScale is > 0 and < 8 ? renderScale : 1;
        listPixels = Math.Clamp((int)Math.Round(ListIconSize * this.renderScale), 16, 64);
        tilePixels = Math.Clamp((int)Math.Round(TileIconSize * this.renderScale), 64, 512);
        ownsStore = sharedStore is null;
        imageStore = sharedStore ?? new PreviewBitmapStore(256);
    }

    /// <summary>The decoded-image storage this view resolves icons through.</summary>
    internal PreviewBitmapStore Store => imageStore;

    /// <summary>Test seam replacing shell extraction; the real ThumbnailProvider is used when null.</summary>
    internal Func<FileEntry, int, bool, CancellationToken, Task<ThumbnailPixels?>>? PixelExtractorOverride { get; set; }

    internal bool UsesThumbnails
    {
        get => tileView;
        set
        {
            if (tileView == value) return;
            tileView = value;
            // Responses from the previous icon size are rejected; metadata and
            // the shared decoded-image store are unaffected.
            ResetImageRequests();
        }
    }

    internal bool SetTileImageSize(double size)
    {
        int pixels = Math.Clamp((int)Math.Round(size * renderScale), 64, 512);
        if (pixels == tilePixels) return false;
        tilePixels = pixels;
        if (tileView) ResetImageRequests();
        return true;
    }

    private void ResetImageRequests()
    {
        DebugLog.Event("preview", $"Image view changed; generation={imageGeneration}; pending={pendingImages.Count}; deferred={deferred.Count}.");
        imageGeneration++;
        pendingImages.Clear();
        deferred.Clear();
        deferredOrder.Clear();
        imageWaiters.Clear();
        StopDeferredTimer();
    }

    internal void RequestIcon(EntryPreview preview)
    {
        if (disposed || ShellRequestsDisabledForTests) return;
        FileEntry entry = preview.Entry;
        string key = ImageKey(entry);
        if (imageStore.TryGet(key, out Bitmap? cached) && cached is not null)
        {
            preview.ApplyIcon(cached);
            return;
        }
        if (failedImages.Contains(key)) return;
        AddImageWaiter(key, preview);
        if (pendingImages.Contains(key) || deferred.Contains(key)) return;
        if (pendingImages.Count >= MaximumPending)
        {
            deferred.Add(key);
            deferredOrder.Enqueue(key);
            StartDeferredTimer();
            return;
        }

        pendingImages.Add(key);
        _ = LoadImageAsync(preview, entry, key, imageGeneration, cancellation.Token);
    }

    /// <summary>Requests metadata for a row; returns false when it must retry later.</summary>
    internal bool RequestMetadata(EntryPreview preview)
    {
        if (disposed || ShellRequestsDisabledForTests) return false;
        string key = MetadataKey(preview.Entry);
        if (metadata.TryGetValue(key, out MediaMetadata? cached))
        {
            preview.ApplyMetadata(cached);
            return true;
        }
        if (!MediaMetadataReader.IsSupported(preview.Entry.FullPath)) return false;
        Task<MediaMetadata?>? running;
        lock (metadataRequests) metadataRequests.TryGetValue(key, out running);
        if (running is not null)
        {
            _ = AttachMetadataAsync(preview, key, running, generation);
            return true;
        }
        if (pendingMetadata.Count >= MaximumPending) return false;
        pendingMetadata.Add(key);
        _ = LoadMetadataAsync(preview, preview.Entry, key, generation, cancellation.Token);
        return true;
    }

    private async Task AttachMetadataAsync(EntryPreview preview, string key, Task<MediaMetadata?> request, int requestGeneration)
    {
        try
        {
            MediaMetadata? result = await request.ConfigureAwait(true);
            if (disposed || requestGeneration != generation) return;
            preview.ApplyMetadata(result);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or ExternalException or InvalidOperationException) { }
    }

    /// <summary>Drops every cached image, for example after navigating to another folder.</summary>
    internal void Reset()
    {
        DebugLog.Event("preview", $"Reset requested; generation={generation}; images={pendingImages.Count}; metadata={pendingMetadata.Count}.");
        generation++;
        imageGeneration++;
        cancellation.Cancel();
        cancellation.Dispose();
        cancellation = new CancellationTokenSource();
        pendingImages.Clear();
        pendingMetadata.Clear();
        deferred.Clear();
        deferredOrder.Clear();
        imageWaiters.Clear();
        failedImages.Clear();
        failedOrder.Clear();
        metadata.Clear();
        metadataOrder.Clear();
        // Published bitmaps are owned by their live references (the displayed
        // Image.Source and the row's weak reference); the shared store is kept.
    }

    private async Task LoadImageAsync(EntryPreview preview, FileEntry entry, string key, int requestGeneration, CancellationToken token)
    {
        // Navigation cancels obsolete previews; this is not an image extraction error.
        using var expectedCancellation = DebugLog.ClassifyExpectedCancellation(token);
        ThumbnailPixels? pixels = null;
        try
        {
            bool wantsThumbnail = tileView && !entry.IsDirectory && ThumbnailProvider.IsSupported(entry.FullPath);
            int pixelsRequested = tileView ? tilePixels : listPixels;
            if (PixelExtractorOverride is { } extractor)
            {
                pixels = await extractor(entry, pixelsRequested, wantsThumbnail, token).ConfigureAwait(true);
            }
            else
            {
                pixels = await thumbnails.GetPixelsAsync(entry.FullPath, pixelsRequested,
                    wantsThumbnail, token).ConfigureAwait(true);
                if (pixels is null && wantsThumbnail)
                    pixels = await thumbnails.GetPixelsAsync(entry.FullPath, pixelsRequested, thumbnail: false, token).ConfigureAwait(true);
            }

            if (disposed || requestGeneration != imageGeneration || token.IsCancellationRequested) return;
            if (pixels is null)
            {
                RememberFailure(key);
                PublishImage(key, requestGeneration, null);
                return;
            }

            Bitmap converted;
            try
            {
                converted = ImageConversion.ToAvalonia(pixels);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException or ExternalException or InvalidOperationException)
            {
                RememberFailure(key);
                PublishImage(key, requestGeneration, null);
                return;
            }

            if (disposed || requestGeneration != imageGeneration || token.IsCancellationRequested)
            {
                converted.Dispose();
                return;
            }

            imageStore.Add(key, converted);
            PublishImage(key, requestGeneration, converted);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or ExternalException or InvalidOperationException)
        {
            if (!disposed && requestGeneration == imageGeneration)
            {
                RememberFailure(key);
                PublishImage(key, requestGeneration, null);
            }
        }
        finally
        {
            if (!disposed && requestGeneration == imageGeneration)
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

    private void AddImageWaiter(string key, EntryPreview preview)
    {
        if (!imageWaiters.TryGetValue(key, out List<EntryPreview>? waiters))
            imageWaiters[key] = waiters = [];
        if (!waiters.Contains(preview)) waiters.Add(preview);
    }

    /// <summary>Publishes one decoded bitmap to every row that requested the same key.</summary>
    private void PublishImage(string key, int requestGeneration, Bitmap? bitmap)
    {
        if (disposed || requestGeneration != imageGeneration) return;
        if (!imageWaiters.Remove(key, out List<EntryPreview>? waiters)) return;
        if (bitmap is null) return;
        foreach (EntryPreview waiter in waiters) waiter.ApplyIcon(bitmap);
    }

    /// <summary>Pops deferred keys in FIFO order without copying the deferred map per completion.</summary>
    private void DrainDeferred()
    {
        if (deferred.Count == 0)
        {
            StopDeferredTimer();
            return;
        }
        while (pendingImages.Count < MaximumPending && deferredOrder.Count > 0)
        {
            string key = deferredOrder.Dequeue();
            if (!deferred.Remove(key)) continue;
            if (imageStore.TryGet(key, out Bitmap? cached) && cached is not null)
            {
                if (imageWaiters.Remove(key, out List<EntryPreview>? sameKey)) ApplyToWaiters(sameKey, cached);
                continue;
            }
            if (failedImages.Contains(key))
            {
                imageWaiters.Remove(key, out _);
                continue;
            }
            if (!imageWaiters.TryGetValue(key, out List<EntryPreview>? waiters) || waiters.Count == 0) continue;
            if (!pendingImages.Add(key)) continue;
            EntryPreview first = waiters[0];
            _ = LoadImageAsync(first, first.Entry, key, imageGeneration, cancellation.Token);
        }
        if (deferred.Count == 0) StopDeferredTimer();
    }

    private static void ApplyToWaiters(List<EntryPreview>? waiters, Bitmap bitmap)
    {
        if (waiters is null) return;
        foreach (EntryPreview waiter in waiters) waiter.ApplyIcon(bitmap);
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
        DebugLog.Event("preview", $"Disposing; generation={generation}; images={pendingImages.Count}; metadata={pendingMetadata.Count}.");
        disposed = true;
        StopDeferredTimer();
        cancellation.Cancel();
        cancellation.Dispose();
        if (ownsStore) imageStore.Dispose();
        metadata.Clear();
        metadataOrder.Clear();
        lock (metadataRequests) metadataRequests.Clear();
        failedImages.Clear();
        failedOrder.Clear();
        pendingImages.Clear();
        pendingMetadata.Clear();
        deferred.Clear();
        deferredOrder.Clear();
        imageWaiters.Clear();
    }
}
