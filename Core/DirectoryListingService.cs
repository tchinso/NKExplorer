#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Threading;
using System.Threading.Tasks;

namespace NKExplorer.Core;

/// <summary>
/// Process-wide reservation of extra worker threads. A parallel operation
/// reserves as many additional workers as are currently free (never more than
/// the CPU limit) and falls back to the serial path when none are available;
/// operations never wait for each other.
/// </summary>
internal static class ParallelWorkBudget
{
    private static int reservedWorkers;

    internal static int MaxDegree => Math.Clamp(Environment.ProcessorCount - 1, 1, 8);
    internal static int FilterDegree => Math.Min(4, MaxDegree);

    internal static bool TryReserve(int requested, out int granted, out int reserved)
    {
        requested = Math.Clamp(requested, 1, MaxDegree);
        while (true)
        {
            int current = Volatile.Read(ref reservedWorkers);
            int available = MaxDegree - current;
            if (available <= 0)
            {
                granted = 0;
                reserved = 0;
                return false;
            }
            int take = Math.Min(requested, available);
            if (Interlocked.CompareExchange(ref reservedWorkers, current + take, current) != current) continue;
            granted = take;
            reserved = take;
            return true;
        }
    }

    internal static void Release(int reserved)
    {
        if (reserved > 0) Interlocked.Add(ref reservedWorkers, -reserved);
    }
}

/// <summary>
/// Reads directory metadata off the UI thread and sorts a snapshot for display.
/// A new query can cancel an obsolete one without waiting for it to finish.
/// </summary>
public sealed class DirectoryListingService
{
    internal const int FilterParallelThreshold = 65_536;
    internal const int NameSortParallelThreshold = 65_536;
    internal const int SizeModifiedSortParallelThreshold = 131_072;
    internal const int MediaSortParallelThreshold = 65_536;
    internal const int MinimumSegmentSize = 16_384;

    public Task<List<FileEntry>> ListAsync(
        string directoryPath,
        DirectoryQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        DirectoryQuery options = query ?? new DirectoryQuery();
        return Task.Run(() => List(directoryPath, options, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Filters and sorts an existing snapshot without reading the directory again.
    /// The caller must not mutate the input collection until the task completes.
    /// </summary>
    public Task<List<FileEntry>> FilterAndSortAsync(
        IReadOnlyList<FileEntry> entries,
        DirectoryQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        DirectoryQuery options = query ?? new DirectoryQuery();
        return Task.Run(() => FilterAndSort(entries, options, cancellationToken), cancellationToken);
    }

    /// <summary>Combined synchronous filter and sort for a background worker.</summary>
    internal List<FileEntry> FilterAndSort(IReadOnlyList<FileEntry> entries, DirectoryQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(query);
        List<FileEntry> filtered = FilterCore(entries, query, cancellationToken);
        // Cached filtering always sorts its output; SkipSort only affects enumeration.
        return SortToList(filtered, query, cancellationToken);
    }

    /// <summary>Applies the hidden and name filters to an existing snapshot.</summary>
    internal Task<List<FileEntry>> FilterAsync(
        IReadOnlyList<FileEntry> entries,
        DirectoryQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        DirectoryQuery options = query ?? new DirectoryQuery();
        return Task.Run(() => FilterCore(entries, options, cancellationToken), cancellationToken);
    }

    /// <summary>Sorts a caller-owned list in place; the view can add per-column data to the query.</summary>
    internal Task<List<FileEntry>> SortAsync(
        List<FileEntry> entries,
        DirectoryQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        DirectoryQuery options = query ?? new DirectoryQuery();
        return Task.Run(() =>
        {
            if (options.SkipSort) return entries;
            List<FileEntry> sorted = SortToList(entries, options, cancellationToken);
            if (!ReferenceEquals(sorted, entries))
            {
                entries.Clear();
                entries.AddRange(sorted);
            }
            return entries;
        }, cancellationToken);
    }

    private static List<FileEntry> List(string directoryPath, DirectoryQuery query, CancellationToken cancellationToken)
    {
        List<FileEntry> entries = ReadEntries(directoryPath, query, cancellationToken);
        if (!query.SkipSort) entries = SortToList(entries, query, cancellationToken);
        return entries;
    }

    /// <summary>
    /// Enumerates one directory using the Windows directory record. The indexer
    /// reuses this path so it never creates a FileInfo or a second stat per item.
    /// </summary>
    internal static List<FileEntry> ReadEntries(string directoryPath, DirectoryQuery query,
        CancellationToken cancellationToken)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            BufferSize = 64 * 1024
        };

        var enumeration = new FileSystemEnumerable<FileEntry>(
            directoryPath,
            static (ref FileSystemEntry item) => new FileEntry(
                item.FileName.ToString(),
                item.ToFullPath(),
                item.IsDirectory,
                item.IsDirectory ? 0 : item.Length,
                item.LastWriteTimeUtc,
                item.Attributes),
            options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry item) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Include(item.FileName, item.Attributes, query);
            }
        };

        var entries = new List<FileEntry>();
        foreach (FileEntry entry in enumeration)
            entries.Add(entry);

        cancellationToken.ThrowIfCancellationRequested();
        return entries;
    }

    private static List<FileEntry> FilterCore(IReadOnlyList<FileEntry> entries, DirectoryQuery query,
        CancellationToken cancellationToken)
    {
        int count = entries.Count;
        cancellationToken.ThrowIfCancellationRequested();

        // Empty filter with hidden entries shown is a bulk copy.
        if (query.ShowHidden && query.Filter.Length == 0)
        {
            var copy = new List<FileEntry>(count);
            if (entries is FileEntry[] array) copy.AddRange(array);
            else if (entries is List<FileEntry> list) copy.AddRange(list);
            else
            {
                for (int index = 0; index < count; index++)
                {
                    if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    copy.Add(entries[index]);
                }
            }
            return copy;
        }

        if (query.Filter.Length > 0 && count >= FilterParallelThreshold &&
            (entries is FileEntry[] || entries is List<FileEntry>))
        {
            int wanted = Math.Min(ParallelWorkBudget.FilterDegree, Math.Max(1, count / MinimumSegmentSize));
            if (wanted > 1 && ParallelWorkBudget.TryReserve(wanted, out int granted, out int reserved))
            {
                try { return FilterParallel(entries, query, cancellationToken, granted); }
                finally { ParallelWorkBudget.Release(reserved); }
            }
        }
        return FilterSerial(entries, query, cancellationToken);
    }

    private static List<FileEntry> FilterSerial(IReadOnlyList<FileEntry> entries, DirectoryQuery query,
        CancellationToken cancellationToken)
    {
        int count = entries.Count;
        var filtered = new List<FileEntry>(Math.Min(count, 4096));
        for (int i = 0; i < count; i++)
        {
            if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            FileEntry entry = entries[i];
            if (Include(entry.Name.AsSpan(), entry.Attributes, query)) filtered.Add(entry);
        }
        return filtered;
    }

    private static List<FileEntry> FilterParallel(IReadOnlyList<FileEntry> entries, DirectoryQuery query,
        CancellationToken cancellationToken, int degree)
    {
        int count = entries.Count;
        int segmentSize = (count + degree - 1) / degree;
        var parts = new List<FileEntry>[degree];
        try
        {
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = degree,
                CancellationToken = cancellationToken
            };
            Parallel.For(0, degree, options, part =>
            {
                int start = part * segmentSize;
                int end = Math.Min(count, start + segmentSize);
                var local = new List<FileEntry>(Math.Min(end - start, 1024));
                for (int index = start; index < end; index++)
                {
                    if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    FileEntry entry = entries[index];
                    if (Include(entry.Name.AsSpan(), entry.Attributes, query)) local.Add(entry);
                }
                parts[part] = local;
            });
        }
        catch (AggregateException error) when (error.InnerExceptions.All(inner => inner is OperationCanceledException))
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        int total = 0;
        foreach (List<FileEntry>? part in parts) total += part?.Count ?? 0;
        var result = new List<FileEntry>(total);
        foreach (List<FileEntry>? part in parts)
        {
            if (part is null) continue;
            result.AddRange(part);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static bool Include(ReadOnlySpan<char> name, FileAttributes attributes, DirectoryQuery query)
    {
        if (!query.ShowHidden &&
            ((attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 ||
             (name.Length > 0 && name[0] == '.')))
            return false;

        return string.IsNullOrEmpty(query.Filter) ||
            name.Contains(query.Filter.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    private static List<FileEntry> SortToList(List<FileEntry> entries, DirectoryQuery query,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int count = entries.Count;
        if (count <= 1) return entries;

        if (query.SortBy is DirectorySortColumn.Size or DirectorySortColumn.Resolution or DirectorySortColumn.Duration)
            return SortByPreparedKeys(entries, query, cancellationToken);

        int threshold = query.SortBy == DirectorySortColumn.Modified
            ? SizeModifiedSortParallelThreshold : NameSortParallelThreshold;
        if (count >= threshold)
        {
            int wanted = Math.Min(ParallelWorkBudget.MaxDegree, Math.Max(1, count / MinimumSegmentSize));
            if (wanted > 1 && ParallelWorkBudget.TryReserve(wanted, out int granted, out int reserved))
            {
                try { return SortDirectParallel(entries, query, cancellationToken, granted); }
                finally { ParallelWorkBudget.Release(reserved); }
            }
        }
        SortDirectSerial(entries, query, cancellationToken);
        return entries;
    }

    private static void SortDirectSerial(List<FileEntry> entries, DirectoryQuery query, CancellationToken token)
    {
        try
        {
            entries.Sort(new EntryComparer(query.SortBy, query.Descending, query.SortContext, token));
        }
        catch (InvalidOperationException exception) when (
            exception.InnerException is OperationCanceledException && token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (InvalidOperationException exception) when (exception.InnerException is OperationCanceledException canceled)
        {
            throw new OperationCanceledException(canceled.CancellationToken);
        }
        token.ThrowIfCancellationRequested();
    }

    private static List<FileEntry> SortDirectParallel(List<FileEntry> entries, DirectoryQuery query,
        CancellationToken cancellationToken, int degree)
    {
        int count = entries.Count;
        int segmentSize = (count + degree - 1) / degree;
        FileEntry[] work = ArrayPool<FileEntry>.Shared.Rent(count);
        FileEntry[] buffer = ArrayPool<FileEntry>.Shared.Rent(count);
        try
        {
            entries.CopyTo(work, 0);
            try
            {
                var options = new ParallelOptions
                {
                    MaxDegreeOfParallelism = degree,
                    CancellationToken = cancellationToken
                };
                Parallel.For(0, degree, options, part =>
                {
                    int start = part * segmentSize;
                    int length = Math.Min(count, start + segmentSize) - start;
                    if (length <= 0) return;
                    Array.Sort(work, start, length,
                        new EntryComparer(query.SortBy, query.Descending, query.SortContext, cancellationToken));
                });
            }
            catch (AggregateException error) when (AllCanceled(error, cancellationToken))
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (InvalidOperationException error) when (IsCanceled(error, cancellationToken))
            {
                throw new OperationCanceledException(cancellationToken);
            }

            FileEntry[] sorted = MergeRuns(work, buffer, count, segmentSize,
                () => new EntryComparer(query.SortBy, query.Descending, query.SortContext, cancellationToken),
                cancellationToken);
            var result = new List<FileEntry>(count);
            for (int index = 0; index < count; index++) result.Add(sorted[index]);
            return result;
        }
        finally
        {
            Array.Clear(work, 0, count);
            Array.Clear(buffer, 0, count);
            ArrayPool<FileEntry>.Shared.Return(work);
            ArrayPool<FileEntry>.Shared.Return(buffer);
        }
    }

    /// <summary>Merges adjacent already-sorted runs between two pooled arrays without per-run copies.</summary>
    private static T[] MergeRuns<T>(T[] work, T[] buffer, int count, int initialRun,
        Func<IComparer<T>> createComparer, CancellationToken cancellationToken)
    {
        T[] source = work;
        T[] destination = buffer;
        int run = initialRun;
        while (run < count)
        {
            for (int start = 0; start < count; start += run * 2)
            {
                int middle = Math.Min(count, start + run);
                int end = Math.Min(count, start + run * 2);
                if (middle >= end)
                {
                    Array.Copy(source, start, destination, start, end - start);
                    continue;
                }
                IComparer<T> comparer = createComparer();
                int left = start, right = middle, output = start;
                while (left < middle && right < end)
                {
                    if ((output & 2047) == 0) cancellationToken.ThrowIfCancellationRequested();
                    destination[output++] = comparer.Compare(source[left], source[right]) <= 0
                        ? source[left++] : source[right++];
                }
                while (left < middle) destination[output++] = source[left++];
                while (right < end) destination[output++] = source[right++];
            }
            (source, destination) = (destination, source);
            run = run > count / 2 ? count : run * 2;
        }
        return source;
    }

    private static bool AllCanceled(AggregateException error, CancellationToken token) =>
        token.IsCancellationRequested && error.InnerExceptions.All(IsCanceledException);

    private static bool IsCanceled(Exception error, CancellationToken token) =>
        token.IsCancellationRequested && (error is OperationCanceledException ||
            (error is InvalidOperationException && error.InnerException is not null && IsCanceled(error.InnerException, token)));

    private static bool IsCanceledException(Exception error) =>
        error is OperationCanceledException ||
        (error is AggregateException aggregate && aggregate.InnerExceptions.All(IsCanceledException)) ||
        (error is InvalidOperationException && error.InnerException is not null && IsCanceledException(error.InnerException));

    private struct KeyEntry
    {
        internal int Index;
        internal bool Known;
        internal long Primary;
        internal int Secondary;
        internal int Tertiary;
    }

    private static List<FileEntry> SortByPreparedKeys(List<FileEntry> entries, DirectoryQuery query,
        CancellationToken cancellationToken)
    {
        int count = entries.Count;
        KeyEntry[] work = ArrayPool<KeyEntry>.Shared.Rent(count);
        KeyEntry[] buffer = ArrayPool<KeyEntry>.Shared.Rent(count);
        try
        {
            // Pooled storage can hold stale values; clear the logical prefix first.
            Array.Clear(work, 0, count);
            DirectorySortContext? context = query.SortContext;
            IReadOnlyDictionary<string, MediaSortKey>? mediaKeys = context?.MediaKeys;
            Func<string, long?>? folderSize = context?.FolderSize;
            for (int index = 0; index < count; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                FileEntry entry = entries[index];
                ref KeyEntry item = ref work[index];
                item.Index = index;
                switch (query.SortBy)
                {
                    case DirectorySortColumn.Size:
                        if (!entry.IsDirectory)
                        {
                            item.Known = true;
                            item.Primary = entry.Length;
                        }
                        else if (folderSize?.Invoke(entry.FullPath) is { } size)
                        {
                            item.Known = true;
                            item.Primary = size;
                        }
                        break;
                    case DirectorySortColumn.Resolution:
                        if (mediaKeys is not null && mediaKeys.TryGetValue(entry.FullPath, out MediaSortKey resolution) && resolution.HasResolution)
                        {
                            item.Known = true;
                            item.Primary = resolution.PixelCount;
                            item.Secondary = resolution.Width!.Value;
                            item.Tertiary = resolution.Height!.Value;
                        }
                        break;
                    default:
                        if (mediaKeys is not null && mediaKeys.TryGetValue(entry.FullPath, out MediaSortKey duration) && duration.DurationTicks is { } ticks)
                        {
                            item.Known = true;
                            item.Primary = ticks;
                        }
                        break;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();

            int wanted = Math.Min(ParallelWorkBudget.MaxDegree, Math.Max(1, count / MinimumSegmentSize));
            int degree = 1;
            int reserved = 0;
            bool parallel = count >= MediaSortParallelThreshold && wanted > 1 &&
                ParallelWorkBudget.TryReserve(wanted, out degree, out reserved);
            KeyEntry[] sorted;
            try
            {
                if (parallel)
                {
                    int segmentSize = (count + degree - 1) / degree;
                    try
                    {
                        var options = new ParallelOptions
                        {
                            MaxDegreeOfParallelism = degree,
                            CancellationToken = cancellationToken
                        };
                        Parallel.For(0, degree, options, part =>
                        {
                            int start = part * segmentSize;
                            int length = Math.Min(count, start + segmentSize) - start;
                            if (length <= 0) return;
                            Array.Sort(work, start, length,
                                new KeyEntryComparer(entries, query.SortBy, query.Descending, cancellationToken));
                        });
                    }
                    catch (AggregateException error) when (AllCanceled(error, cancellationToken))
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }
                    catch (InvalidOperationException error) when (IsCanceled(error, cancellationToken))
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }
                    sorted = MergeRuns(work, buffer, count, segmentSize,
                        () => new KeyEntryComparer(entries, query.SortBy, query.Descending, cancellationToken),
                        cancellationToken);
                }
                else
                {
                    try
                    {
                        Array.Sort(work, 0, count, new KeyEntryComparer(entries, query.SortBy, query.Descending, cancellationToken));
                    }
                    catch (InvalidOperationException error) when (IsCanceled(error, cancellationToken))
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }
                    sorted = work;
                }

                var result = new List<FileEntry>(count);
                for (int index = 0; index < count; index++)
                {
                    if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                    result.Add(entries[sorted[index].Index]);
                }
                return result;
            }
            finally
            {
                if (reserved > 0) ParallelWorkBudget.Release(reserved);
            }
        }
        finally
        {
            Array.Clear(work, 0, count);
            Array.Clear(buffer, 0, count);
            ArrayPool<KeyEntry>.Shared.Return(work);
            ArrayPool<KeyEntry>.Shared.Return(buffer);
        }
    }

    /// <summary>Orders value-typed key entries without per-comparison dictionary lookups or callbacks.</summary>
    private sealed class KeyEntryComparer : IComparer<KeyEntry>
    {
        private readonly List<FileEntry> entries;
        private readonly DirectorySortColumn column;
        private readonly bool descending;
        private readonly CancellationToken cancellationToken;
        private int comparisons;

        internal KeyEntryComparer(List<FileEntry> entries, DirectorySortColumn column, bool descending,
            CancellationToken cancellationToken)
        {
            this.entries = entries;
            this.column = column;
            this.descending = descending;
            this.cancellationToken = cancellationToken;
        }

        public int Compare(KeyEntry left, KeyEntry right)
        {
            if ((++comparisons & 2047) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (left.Index == right.Index) return 0;
            FileEntry leftEntry = entries[left.Index];
            FileEntry rightEntry = entries[right.Index];
            if (leftEntry.IsDirectory != rightEntry.IsDirectory) return leftEntry.IsDirectory ? -1 : 1;
            if (left.Known != right.Known) return left.Known ? -1 : 1;
            int result = 0;
            if (left.Known)
            {
                result = left.Primary.CompareTo(right.Primary);
                if (result == 0 && column == DirectorySortColumn.Resolution)
                {
                    result = left.Secondary.CompareTo(right.Secondary);
                    if (result == 0) result = left.Tertiary.CompareTo(right.Tertiary);
                }
                if (descending) result = -result;
            }
            if (result == 0) result = EntryComparer.CompareNames(leftEntry, rightEntry);
            return result;
        }
    }

    internal sealed class EntryComparer : IComparer<FileEntry>
    {
        private readonly DirectorySortColumn _column;
        private readonly bool _descending;
        private readonly DirectorySortContext? _context;
        private readonly CancellationToken _cancellationToken;
        private int _comparisons;

        public EntryComparer(DirectorySortColumn column, bool descending, DirectorySortContext? context,
            CancellationToken cancellationToken)
        {
            _column = column;
            _descending = descending;
            _context = context;
            _cancellationToken = cancellationToken;
        }

        public int Compare(FileEntry? left, FileEntry? right)
        {
            if ((++_comparisons & 2047) == 0)
                _cancellationToken.ThrowIfCancellationRequested();

            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;

            // Folders stay above files in both ascending and descending order.
            if (left.IsDirectory != right.IsDirectory)
                return left.IsDirectory ? -1 : 1;

            int result = _column switch
            {
                DirectorySortColumn.Name => Directional(StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name)),
                DirectorySortColumn.Extension => Directional(StringComparer.OrdinalIgnoreCase.Compare(left.Extension, right.Extension)),
                DirectorySortColumn.Size => CompareSize(left, right),
                DirectorySortColumn.Modified => Directional(left.LastWriteTime.CompareTo(right.LastWriteTime)),
                DirectorySortColumn.Resolution => CompareMedia(left, right, resolution: true),
                DirectorySortColumn.Duration => CompareMedia(left, right, resolution: false),
                _ => Directional(StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name))
            };

            if (result == 0 && _column == DirectorySortColumn.Name)
            {
                // The primary comparison already established name equality (case-insensitive).
                result = StringComparer.Ordinal.Compare(left.Name, right.Name);
                if (result == 0) result = StringComparer.OrdinalIgnoreCase.Compare(left.FullPath, right.FullPath);
                if (result == 0) result = StringComparer.Ordinal.Compare(left.FullPath, right.FullPath);
                return result;
            }
            if (result == 0) result = CompareNames(left, right);
            return result;
        }

        internal static int CompareNames(FileEntry left, FileEntry right)
        {
            int result = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            if (result == 0) result = StringComparer.Ordinal.Compare(left.Name, right.Name);
            if (result == 0) result = StringComparer.OrdinalIgnoreCase.Compare(left.FullPath, right.FullPath);
            if (result == 0) result = StringComparer.Ordinal.Compare(left.FullPath, right.FullPath);
            return result;
        }

        private int Directional(int result) => _descending ? -result : result;

        private int CompareSize(FileEntry left, FileEntry right)
        {
            long? leftSize = SizeOf(left);
            long? rightSize = SizeOf(right);
            bool leftKnown = leftSize is not null;
            bool rightKnown = rightSize is not null;
            // An unknown folder total is not zero; keep it last in both directions.
            if (leftKnown != rightKnown) return leftKnown ? -1 : 1;
            if (!leftKnown) return 0;
            return Directional(leftSize!.Value.CompareTo(rightSize!.Value));
        }

        private long? SizeOf(FileEntry entry) =>
            entry.IsDirectory ? _context?.FolderSize?.Invoke(entry.FullPath) : entry.Length;

        private int CompareMedia(FileEntry left, FileEntry right, bool resolution)
        {
            MediaSortKey leftKey = KeyOf(left);
            MediaSortKey rightKey = KeyOf(right);
            bool leftKnown = resolution ? leftKey.HasResolution : leftKey.HasDuration;
            bool rightKnown = resolution ? rightKey.HasResolution : rightKey.HasDuration;
            // Unknown values are unavailable rather than small, so they are last
            // in both directions.
            if (leftKnown != rightKnown) return leftKnown ? -1 : 1;
            if (!leftKnown) return 0;

            int result = resolution
                ? CompareResolution(leftKey, rightKey)
                : leftKey.DurationTicks!.Value.CompareTo(rightKey.DurationTicks!.Value);
            return Directional(result);
        }

        private static int CompareResolution(MediaSortKey left, MediaSortKey right)
        {
            int result = left.PixelCount.CompareTo(right.PixelCount);
            if (result == 0) result = left.Width!.Value.CompareTo(right.Width!.Value);
            if (result == 0) result = left.Height!.Value.CompareTo(right.Height!.Value);
            return result;
        }

        private MediaSortKey KeyOf(FileEntry entry) =>
            _context?.MediaKeys is { } keys && keys.TryGetValue(entry.FullPath, out MediaSortKey value)
                ? value : default;
    }
}