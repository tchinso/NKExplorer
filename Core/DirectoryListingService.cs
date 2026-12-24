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
            var filtered = new List<FileEntry>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                if ((i & 255) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                FileEntry entry = entries[i];
                if (Include(entry.Name.AsSpan(), entry.Attributes, options))
                    filtered.Add(entry);
            }

            Sort(filtered, options, cancellationToken);
            return filtered;
        }, cancellationToken);
    }

    private static List<FileEntry> List(string directoryPath, DirectoryQuery query, CancellationToken cancellationToken)
    {
        // FileSystemEnumerable exposes the OS directory record directly. This
        // avoids creating a FileInfo and making a separate stat call per item.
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
        if (!query.SkipSort)
            Sort(entries, query, cancellationToken);
        return entries;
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
            entries.Sort(new EntryComparer(query.SortBy, query.Descending, cancellationToken));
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
        private readonly CancellationToken _cancellationToken;
        private int _comparisons;

        public EntryComparer(DirectorySortColumn column, bool descending, CancellationToken cancellationToken)
        {
            _column = column;
            _descending = descending;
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

            return _descending ? CompareFields(right, left) : CompareFields(left, right);
        }

        private int CompareFields(FileEntry left, FileEntry right)
        {
            int result = _column switch
            {
                DirectorySortColumn.Extension => StringComparer.OrdinalIgnoreCase.Compare(left.Extension, right.Extension),
                DirectorySortColumn.Size => left.Length.CompareTo(right.Length),
                DirectorySortColumn.Modified => left.LastWriteTime.CompareTo(right.LastWriteTime),
                _ => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name)
            };

            if (result == 0)
                result = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            if (result == 0)
                result = StringComparer.Ordinal.Compare(left.Name, right.Name);
            return result;
        }
    }
}
