#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Threading;
using System.Threading.Tasks;

namespace NKExplorer.Core;

/// <summary>
/// Reads directory metadata off the UI thread and sorts a snapshot for display.
/// A new query can cancel an obsolete one without waiting for it to finish.
/// </summary>
public sealed class DirectoryListingService
{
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
        return Task.Run(() =>
        {
            List<FileEntry> filtered = FilterCore(entries, options, cancellationToken);
            Sort(filtered, options, cancellationToken);
            return filtered;
        }, cancellationToken);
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
            Sort(entries, options, cancellationToken);
            return entries;
        }, cancellationToken);
    }

    private static List<FileEntry> List(string directoryPath, DirectoryQuery query, CancellationToken cancellationToken)
    {
        List<FileEntry> entries = ReadEntries(directoryPath, query, cancellationToken);
        if (!query.SkipSort)
            Sort(entries, query, cancellationToken);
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
        var filtered = new List<FileEntry>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            if ((i & 255) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            FileEntry entry = entries[i];
            if (Include(entry.Name.AsSpan(), entry.Attributes, query))
                filtered.Add(entry);
        }
        return filtered;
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

    private static void Sort(List<FileEntry> entries, DirectoryQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            entries.Sort(new EntryComparer(query.SortBy, query.Descending, query.SortContext, cancellationToken));
        }
        catch (InvalidOperationException exception) when (
            exception.InnerException is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            // List<T>.Sort wraps exceptions thrown by a comparer.
            throw new OperationCanceledException(cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private sealed class EntryComparer : IComparer<FileEntry>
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
            if ((++_comparisons & 4095) == 0)
                _cancellationToken.ThrowIfCancellationRequested();

            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;

            // Folders stay above files in both ascending and descending order.
            if (left.IsDirectory != right.IsDirectory)
                return left.IsDirectory ? -1 : 1;

            int result = _column switch
            {
                DirectorySortColumn.Extension => Directional(StringComparer.OrdinalIgnoreCase.Compare(left.Extension, right.Extension)),
                DirectorySortColumn.Size => CompareSize(left, right),
                DirectorySortColumn.Modified => Directional(left.LastWriteTime.CompareTo(right.LastWriteTime)),
                DirectorySortColumn.Resolution => CompareMedia(left, right, resolution: true),
                DirectorySortColumn.Duration => CompareMedia(left, right, resolution: false),
                _ => Directional(StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name))
            };

            if (result == 0) result = CompareNames(left, right);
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

        private static int CompareNames(FileEntry left, FileEntry right)
        {
            int result = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            if (result == 0) result = StringComparer.Ordinal.Compare(left.Name, right.Name);
            if (result == 0) result = StringComparer.OrdinalIgnoreCase.Compare(left.FullPath, right.FullPath);
            if (result == 0) result = StringComparer.Ordinal.Compare(left.FullPath, right.FullPath);
            return result;
        }
    }
}
