using System.Collections;
using Avalonia.Threading;
using NKExplorer.Core;
using NKExplorer.Media;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

/// <summary>Independent correctness checks for the optimized listing, index and preview paths.</summary>
internal static class ListingPerformanceTests
{
    internal static Task TestSortingAndIndexBoundaries(string sandbox)
    {
        foreach (int count in new[] { 65_535, 65_536, 131_071, 131_072, 131_073 })
        {
            FileEntry[] entries = SyntheticEntries(count);
            var folderSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var media = new Dictionary<string, MediaSortKey>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < entries.Length; i++)
            {
                if (entries[i].IsDirectory) folderSizes[entries[i].FullPath] = i % 17;
                media[entries[i].FullPath] = new MediaSortKey(i % 4 == 0 ? null : 10 + i % 7,
                    i % 4 == 0 ? null : 20 + i % 5, i % 3 == 0 ? null : i % 11);
            }
            var counter = new CountingMedia(media);
            var context = new DirectorySortContext { MediaKeys = counter, FolderSize = path => folderSizes.GetValueOrDefault(path) };
            var service = new DirectoryListingService();
            foreach (DirectorySortColumn column in Enum.GetValues<DirectorySortColumn>())
            {
                foreach (bool descending in new[] { false, true })
                {
                    var query = new DirectoryQuery { ShowHidden = true, SortBy = column, Descending = descending, SortContext = context };
                    int lookupsBefore = counter.Lookups;
                    List<FileEntry> actual = service.FilterAndSortAsync(entries, query).GetAwaiter().GetResult();
                    List<FileEntry> expected = ReferenceSort(entries, column, descending, folderSizes, media);
                    Check(actual.Count == expected.Count && actual.Select(e => e.FullPath).SequenceEqual(expected.Select(e => e.FullPath), StringComparer.Ordinal),
                        $"Optimized sort differs from the serial reference at {count:N0} items, {column}, descending={descending}.");
                    if (column is DirectorySortColumn.Resolution or DirectorySortColumn.Duration)
                    {
                        Check(counter.Lookups - lookupsBefore <= entries.Length,
                            $"Media sort looked up keys {counter.Lookups - lookupsBefore:N0} times for {entries.Length:N0} entries instead of once per item.");
                    }
                }
            }
        }

        // A cancelled token must surface as OperationCanceledException carrying that token.
        var cancelSource = new CancellationTokenSource();
        FileEntry[] large = SyntheticEntries(70_000);
        cancelSource.Cancel();
        bool canceled = false;
        try { new DirectoryListingService().FilterAndSortAsync(large, new DirectoryQuery { ShowHidden = true }, cancelSource.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException error) when (error.CancellationToken == cancelSource.Token) { canceled = true; }
        Check(canceled, "A pre-cancelled listing did not throw OperationCanceledException with the caller token.");

        // Cancellation raised from inside a size callback during key preparation propagates.
        using var midCancel = new CancellationTokenSource();
        int calls = 0;
        // First sort with one dataset, then reuse pooled buffers with a dataset that
        // has missing media keys; stale pooled key entries must never leak through.
        var tricky = new Dictionary<string, MediaSortKey>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < large.Length; i++) tricky[large[i].FullPath] = new MediaSortKey(i % 4 == 0 ? null : 100 + i % 3, i % 4 == 0 ? null : 200, i % 5 == 0 ? null : i % 7);
        List<FileEntry> pooled = new DirectoryListingService().FilterAndSortAsync(large, new DirectoryQuery
        {
            ShowHidden = true, SortBy = DirectorySortColumn.Resolution, SortContext = new DirectorySortContext { MediaKeys = tricky }
        }).GetAwaiter().GetResult();
        List<FileEntry> pooledReference = ReferenceSort(large, DirectorySortColumn.Resolution, false, new Dictionary<string, long>(), tricky);
        Check(pooled.Select(e => e.FullPath).SequenceEqual(pooledReference.Select(e => e.FullPath), StringComparer.Ordinal),
            "Pooled key buffers retained stale data across sorts.");
        var cancelOnSize = new DirectorySortContext
        {
            FolderSize = _ =>
            {
                if (++calls == 5) midCancel.Cancel();
                return 1;
            }
        };
        bool callbackCanceled = false;
        try
        {
            new DirectoryListingService().FilterAndSortAsync(large, new DirectoryQuery
            {
                ShowHidden = true, SortBy = DirectorySortColumn.Size, SortContext = cancelOnSize
            }, midCancel.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException error) when (error.CancellationToken == midCancel.Token) { callbackCanceled = true; }
        Check(callbackCanceled, "Cancellation raised while preparing sort keys did not propagate.");

        // A hidden scope is ignored, but hidden descendants and hidden entries stay filtered.
        string root = @"C:\hidden-root";
        string hiddenFolder = @"C:\hidden-root\hidden", normalChild = @"C:\hidden-root\hidden\normal", hiddenChild = @"C:\hidden-root\hidden\secret";
        var tree = new Dictionary<string, List<FileEntry>>(StringComparer.OrdinalIgnoreCase)
        {
            [root] =
            [
                new FileEntry("hidden", hiddenFolder, true, 0, DateTimeOffset.UnixEpoch, FileAttributes.Hidden | FileAttributes.Directory),
                new FileEntry("needle-root.txt", @"C:\hidden-root\needle-root.txt", false, 1, DateTimeOffset.UnixEpoch, FileAttributes.Normal)
            ],
            [hiddenFolder] =
            [
                new FileEntry("normal", normalChild, true, 0, DateTimeOffset.UnixEpoch, FileAttributes.Directory),
                new FileEntry("secret", hiddenChild, true, 0, DateTimeOffset.UnixEpoch, FileAttributes.Hidden | FileAttributes.Directory),
                new FileEntry("needle-hidden-direct.txt", @"C:\hidden-root\hidden\needle-hidden-direct.txt", false, 1, DateTimeOffset.UnixEpoch, FileAttributes.Normal)
            ],
            [normalChild] = [new FileEntry("needle-inside.txt", @"C:\hidden-root\hidden\normal\needle-inside.txt", false, 1, DateTimeOffset.UnixEpoch, FileAttributes.Normal)],
            [hiddenChild] = [new FileEntry("needle-secret.txt", @"C:\hidden-root\hidden\secret\needle-secret.txt", false, 1, DateTimeOffset.UnixEpoch, FileAttributes.Normal)]
        };
        var index = new DirectoryIndexService((path, token) => tree.TryGetValue(path, out List<FileEntry>? list) ? list : [])
            .BuildAsync(root).GetAwaiter().GetResult();
        List<FileEntry> hiddenScope = index.Search(hiddenFolder, "needle", showHidden: false);
        Check(hiddenScope.Select(e => e.Name).ToHashSet().SetEquals(["needle-hidden-direct.txt", "needle-inside.txt"]),
            "Searching a hidden folder scope with hidden entries off did not include its normal descendants: " +
            string.Join(", ", hiddenScope.Select(e => e.Name)));
        Check(index.Search(hiddenFolder, "needle", showHidden: true).Count == 3, "Hidden descendants were not included when showing hidden items.");
        List<FileEntry> fromRoot = index.Search(root, "needle", showHidden: false);
        Check(fromRoot.Select(e => e.Name).SequenceEqual(["needle-root.txt"]), "Hidden folder contents leaked into a root search.");
        Check(index.GetTotalSize(normalChild) == 1 && index.GetTotalSize(hiddenFolder) == 3 &&
            index.GetTotalSize(root) == 4, "Index totals across hidden folders are wrong.");
        Check(index.Search(root, "", showHidden: true).Count == 7, "Empty filter search did not return every descendant once.");
        return Task.CompletedTask;
    }

    internal static async Task RunUiTests(string sandbox)
    {
        var cache = new PreviewImageCache(1, new PreviewBitmapStore(64));
        PreviewImageCache.ShellRequestsDisabledForTests = false;
        try
        {
            FileEntry[] entries = SyntheticEntries(100_000);
            var lazy = new PreviewEntryList(entries, cache, null, null, 1);
            Check(lazy.Count == entries.Length && lazy.CreatedCount == 0, "A lazy preview list materialized rows before they were read.");
            EntryPreview first = lazy[0], later = lazy[50_000];
            Check(ReferenceEquals(first, lazy[0]) && ReferenceEquals(later, lazy[50_000]) && lazy.CreatedCount == 2,
                "Reading the same row twice created duplicate previews.");
            Check(lazy.IndexOf(first) == 0 && lazy.IndexOf(later) == 50_000 && lazy.Contains(first), "Lazy list index lookup is wrong.");
            var stale = new EntryPreview(entries[1], cache, null, 0, 1);
            Check(!lazy.Contains(stale) && lazy.IndexOf(stale) == -1, "A stale-generation preview was accepted.");
            var oldList = new PreviewEntryList(entries, cache, null, null, 2);
            EntryPreview current = oldList[7];
            Check(!lazy.Contains(current), "A preview from another generation was accepted by the wrong list.");

            var tileRows = new TileRowList(lazy, 7);
            Check(tileRows.Count == (lazy.Count + 6) / 7 && ReferenceEquals(tileRows[3], tileRows[3]) &&
                tileRows[3].Count == 7 && ReferenceEquals(tileRows[3][0], lazy[21]), "Tile row adapter indexing is wrong.");
            Check(tileRows[^1].Count == lazy.Count % 7 && tileRows.Matches(lazy, 7) && !tileRows.Matches(lazy, 8),
                "Tile row layout matching or the final short row is wrong.");
            bool outOfRange = false;
            try { _ = tileRows[3][7]; } catch (ArgumentOutOfRangeException) { outOfRange = true; }
            Check(outOfRange, "TileRowView did not validate its logical range.");

            // More than the 64 in-flight slots must all complete through the FIFO queue.
            cache.PixelExtractorOverride = (entry, size, thumbnail, token) => Task.FromResult<ThumbnailPixels?>(
                new ThumbnailPixels(SolidPixels(4, 4), 4, 4, false));
            int calls = 0;
            cache.PixelExtractorOverride = (entry, size, thumbnail, token) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult<ThumbnailPixels?>(new ThumbnailPixels(SolidPixels(4, 4), 4, 4, false));
            };
            var previews = new List<EntryPreview>();
            for (int index = 0; index < 70; index++)
            {
                var preview = new EntryPreview(new FileEntry($"f{index}.txt", $@"C:\icons\f{index}.txt", false, 1,
                    DateTimeOffset.UnixEpoch, FileAttributes.Normal), cache);
                previews.Add(preview);
                cache.RequestIcon(preview);
            }
            await WaitUntilAsync(() => previews.All(p => p.HasIcon), TimeSpan.FromSeconds(15), "deferred image requests beyond 64 did not complete");
            Check(previews.All(p => p.HasIcon), "Requests beyond the 64-slot limit never received their icon.");
            Check(calls == 70, $"Expected one extraction per unique icon, got {calls}.");

            // A second row for the same key shares one extraction.
            calls = 0;
            var sharedEntry = new FileEntry("same.txt", @"C:\icons\same.txt", false, 1, DateTimeOffset.UnixEpoch, FileAttributes.Normal);
            var a = new EntryPreview(sharedEntry, cache);
            var b = new EntryPreview(sharedEntry, cache);
            cache.RequestIcon(a);
            cache.RequestIcon(b);
            await WaitUntilAsync(() => a.HasIcon && b.HasIcon, TimeSpan.FromSeconds(10), "shared icon waiters did not complete");
            Check(a.HasIcon && b.HasIcon && calls == 1, "Two rows for one key did not share one extraction.");

            // Null extraction is a cached failure and does not stall later rows.
            calls = 0;
            cache.PixelExtractorOverride = (entry, size, thumbnail, token) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult<ThumbnailPixels?>(null);
            };
            var failing = new EntryPreview(new FileEntry("bad.txt", @"C:\icons\bad.txt", false, 1, DateTimeOffset.UnixEpoch, FileAttributes.Normal), cache);
            cache.RequestIcon(failing);
            await WaitUntilAsync(() => !failing.HasIcon && Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5), "failed extraction did not finish");
            cache.RequestIcon(failing);
            await Task.Delay(50);
            Check(calls == 1 && !failing.HasIcon, "A failed image request was not cached.");

            // A view-mode change rejects the late response of the old size.
            var gate = new TaskCompletionSource<ThumbnailPixels?>(TaskCreationOptions.RunContinuationsAsynchronously);
            cache.PixelExtractorOverride = (entry, size, thumbnail, token) => gate.Task;
            var late = new EntryPreview(new FileEntry("late.txt", @"C:\icons\late.txt", false, 1, DateTimeOffset.UnixEpoch, FileAttributes.Normal), cache);
            cache.RequestIcon(late);
            cache.UsesThumbnails = true;
            gate.SetResult(new ThumbnailPixels(SolidPixels(4, 4), 4, 4, false));
            await Task.Delay(80);
            Dispatcher.UIThread.RunJobs();
            Check(!late.HasIcon, "A late icon response from the previous view mode was applied.");

            // Resizing tiles requests a new thumbnail at the chosen display size.
            int requestedPixels = 0;
            cache.PixelExtractorOverride = (entry, size, thumbnail, token) =>
            {
                requestedPixels = size;
                return Task.FromResult<ThumbnailPixels?>(new ThumbnailPixels(SolidPixels(4, 4), 4, 4, false));
            };
            Check(cache.SetTileImageSize(200), "Changing tile thumbnail size was ignored.");
            var scaled = new EntryPreview(new FileEntry("scaled.png", @"C:\icons\scaled.png", false, 1,
                DateTimeOffset.UnixEpoch, FileAttributes.Normal), cache);
            cache.RequestIcon(scaled);
            await WaitUntilAsync(() => scaled.HasIcon, TimeSpan.FromSeconds(5), "resized thumbnail did not load");
            Check(requestedPixels == 200, "The resized tile did not request a matching thumbnail.");
        }
        finally
        {
            cache.Dispose();
            PreviewImageCache.ShellRequestsDisabledForTests = false;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string message)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !condition())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        Check(condition(), message);
    }

    private static byte[] SolidPixels(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = 30; pixels[index + 1] = 60; pixels[index + 2] = 90; pixels[index + 3] = 200;
        }
        return pixels;
    }

    private static FileEntry[] SyntheticEntries(int count)
    {
        var entries = new FileEntry[count];
        for (int index = 0; index < count; index++)
        {
            bool directory = index % 31 == 0;
            string name = $"항목_{index % 2500:D4}_{(index % 13 == 0 ? "needle" : "item")}_{(index % 17 == 0 ? "😺" : "")}";
            string extension = directory ? "" : index % 4 == 0 ? ".txt" : index % 4 == 1 ? ".jpg" : index % 4 == 2 ? ".bin" : ".zip";
            entries[index] = new FileEntry(name + extension, $@"C:\boundary\{index % 7}\{name}{extension}", directory,
                directory ? 0 : (long)(index % 29) * 100, DateTimeOffset.FromUnixTimeSeconds(index % 90000), directory ? FileAttributes.Directory : FileAttributes.Normal);
        }
        return entries;
    }

    private static List<FileEntry> ReferenceSort(IReadOnlyList<FileEntry> entries, DirectorySortColumn column, bool descending,
        Dictionary<string, long> folderSizes, Dictionary<string, MediaSortKey> media)
    {
        var list = entries.ToList();
        int Compare(FileEntry left, FileEntry right)
        {
            if (left.IsDirectory != right.IsDirectory) return left.IsDirectory ? -1 : 1;
            int Directional(int value) => descending ? -value : value;
            int CompareNames()
            {
                int nameOrder = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
                if (nameOrder != 0) return nameOrder;
                nameOrder = StringComparer.Ordinal.Compare(left.Name, right.Name);
                if (nameOrder != 0) return nameOrder;
                nameOrder = StringComparer.OrdinalIgnoreCase.Compare(left.FullPath, right.FullPath);
                return nameOrder != 0 ? nameOrder : StringComparer.Ordinal.Compare(left.FullPath, right.FullPath);
            }
            int result;
            switch (column)
            {
                case DirectorySortColumn.Name:
                    result = Directional(StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
                    if (result != 0) return result;
                    return CompareNames();
                case DirectorySortColumn.Extension:
                    result = Directional(StringComparer.OrdinalIgnoreCase.Compare(left.Extension, right.Extension));
                    break;
                case DirectorySortColumn.Modified:
                    result = Directional(left.LastWriteTime.CompareTo(right.LastWriteTime));
                    break;
                case DirectorySortColumn.Size:
                {
                    long? first = left.IsDirectory ? (folderSizes.TryGetValue(left.FullPath, out long f) ? f : null) : left.Length;
                    long? second = right.IsDirectory ? (folderSizes.TryGetValue(right.FullPath, out long s) ? s : null) : right.Length;
                    if (first is null || second is null) return first is null && second is null ? CompareNames() : first is null ? 1 : -1;
                    result = Directional(first.Value.CompareTo(second.Value));
                    break;
                }
                default:
                {
                    MediaSortKey first = media.TryGetValue(left.FullPath, out MediaSortKey a) ? a : default;
                    MediaSortKey second = media.TryGetValue(right.FullPath, out MediaSortKey b) ? b : default;
                    bool resolution = column == DirectorySortColumn.Resolution;
                    bool knownFirst = resolution ? first.HasResolution : first.HasDuration;
                    bool knownSecond = resolution ? second.HasResolution : second.HasDuration;
                    if (knownFirst != knownSecond) return knownFirst ? -1 : 1;
                    if (!knownFirst) return CompareNames();
                    result = resolution ? first.PixelCount.CompareTo(second.PixelCount) : first.DurationTicks!.Value.CompareTo(second.DurationTicks!.Value);
                    if (resolution && result == 0) result = first.Width!.Value.CompareTo(second.Width!.Value);
                    if (resolution && result == 0) result = first.Height!.Value.CompareTo(second.Height!.Value);
                    result = Directional(result);
                    break;
                }
            }
            return result != 0 ? result : CompareNames();
        }
        list.Sort(Compare);
        return list;
    }

    private sealed class CountingMedia : IReadOnlyDictionary<string, MediaSortKey>
    {
        private readonly IReadOnlyDictionary<string, MediaSortKey> inner;
        public CountingMedia(IReadOnlyDictionary<string, MediaSortKey> inner) => this.inner = inner;
        public int Lookups;
        public bool TryGetValue(string key, out MediaSortKey value)
        {
            Lookups++;
            return inner.TryGetValue(key, out value);
        }
        public MediaSortKey this[string key] => inner[key];
        public IEnumerable<string> Keys => inner.Keys;
        public IEnumerable<MediaSortKey> Values => inner.Values;
        public int Count => inner.Count;
        public bool ContainsKey(string key) => inner.ContainsKey(key);
        public IEnumerator<KeyValuePair<string, MediaSortKey>> GetEnumerator() => inner.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
