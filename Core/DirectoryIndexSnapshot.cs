using System.IO;

namespace NKExplorer.Core;

/// <summary>One completed pass over a folder tree, kept only in memory.</summary>
public sealed record IndexProgress(long FileCount, long DirectoryCount, long TotalBytes);

/// <summary>A file or folder captured by one index build.</summary>
public sealed class IndexedEntry
{
    internal IndexedEntry(string name, string fullPath, bool isDirectory, long length,
        DateTimeOffset lastWriteTime, FileAttributes attributes, int depth, string? parentPath, bool selfHidden)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        Length = length;
        LastWriteTime = lastWriteTime;
        Attributes = attributes;
        Depth = depth;
        ParentPath = parentPath;
        SelfHidden = selfHidden;
    }

    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public long Length { get; }
    public DateTimeOffset LastWriteTime { get; }
    public FileAttributes Attributes { get; }
    public int Depth { get; }
    public string? ParentPath { get; }
    /// <summary>Hidden or system attribute, or a dot-prefixed name.</summary>
    public bool SelfHidden { get; }

    public FileEntry ToFileEntry() =>
        new(Name, FullPath, IsDirectory, IsDirectory ? 0 : Length, LastWriteTime, Attributes);
}

/// <summary>
/// Read-only result of an explicit recursive index. Folder totals are only
/// exposed when every visited child could be read; an incomplete total is never
/// displayed as an exact value.
/// </summary>
public sealed class DirectoryIndexSnapshot
{
    internal readonly record struct FolderTotal(long Bytes, bool Complete);

    private readonly Dictionary<string, IndexedEntry> entriesByPath;
    private readonly Dictionary<string, FolderTotal> folderTotals;
    private readonly HashSet<string> indexedFolders;

    internal DirectoryIndexSnapshot(string root, IReadOnlyList<IndexedEntry> entries,
        Dictionary<string, IndexedEntry> entriesByPath, Dictionary<string, FolderTotal> folderTotals,
        HashSet<string> indexedFolders, long fileCount, long directoryCount,
        int inaccessibleDirectoryCount, bool isComplete)
    {
        this.indexedFolders = indexedFolders;
        Root = root;
        Entries = entries;
        this.entriesByPath = entriesByPath;
        this.folderTotals = folderTotals;
        FileCount = fileCount;
        DirectoryCount = directoryCount;
        InaccessibleDirectoryCount = inaccessibleDirectoryCount;
        IsComplete = isComplete;
    }

    public string Root { get; }
    public IReadOnlyList<IndexedEntry> Entries { get; }
    public long FileCount { get; }
    public long DirectoryCount { get; }
    public int InaccessibleDirectoryCount { get; }
    public bool IsComplete { get; }

    /// <summary>The complete total of an indexed folder, or null when it was not fully read.</summary>
    public long? GetTotalSize(string directoryPath)
    {
        string normalized;
        try { normalized = NormalizePath(directoryPath); }
        catch (ArgumentException) { return null; }
        return folderTotals.TryGetValue(normalized, out FolderTotal total) && total.Complete ? total.Bytes : null;
    }

    /// <summary>True when the folder itself was fully enumerated by this index.</summary>
    public bool IsIndexedFolder(string directoryPath)
    {
        string normalized;
        try { normalized = NormalizePath(directoryPath); }
        catch (ArgumentException) { return false; }
        return indexedFolders.Contains(normalized);
    }

    /// <summary>Finds recursive name matches below one indexed folder, excluding that folder.</summary>
    public List<FileEntry> Search(string scopePath, string filter, bool showHidden,
        CancellationToken cancellationToken = default)
    {
        string scope = NormalizePath(scopePath);
        string prefix = scope.EndsWith(Path.DirectorySeparatorChar) ? scope : scope + Path.DirectorySeparatorChar;
        var results = new List<FileEntry>();
        int examined = 0;
        foreach (IndexedEntry entry in Entries)
        {
            if ((++examined & 2047) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (!entry.FullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            if (!showHidden && IsHiddenWithin(entry, scope)) continue;
            results.Add(entry.ToFileEntry());
        }
        return results;
    }

    /// <summary>Checks hidden state below the search root; the search root itself is not a condition.</summary>
    private bool IsHiddenWithin(IndexedEntry entry, string scope)
    {
        IndexedEntry? current = entry;
        while (current is not null)
        {
            if (string.Equals(current.FullPath, scope, StringComparison.OrdinalIgnoreCase)) break;
            if (current.SelfHidden) return true;
            if (current.ParentPath is not { } parent || !entriesByPath.TryGetValue(parent, out IndexedEntry? parentEntry))
                return false;
            current = parentEntry;
        }
        return false;
    }

    internal static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
}
