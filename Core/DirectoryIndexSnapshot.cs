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
/// displayed as an exact value. Each scanned folder stores its direct children
/// and parent link, so a scoped search walks only the requested subtree.
/// </summary>
public sealed class DirectoryIndexSnapshot
{
    internal sealed class FolderNode
    {
        internal FolderNode(string path, int parent, IndexedEntry? entry, bool selfHidden)
        {
            Path = path;
            Parent = parent;
            Entry = entry;
            SelfHidden = selfHidden;
            Hidden = selfHidden || (parent >= 0); // parent hidden state is folded in by the builder
        }

        internal string Path { get; }
        internal int Parent { get; }
        internal IndexedEntry? Entry { get; }
        internal bool SelfHidden { get; }
        internal bool Hidden { get; set; }
        internal List<IndexedEntry> Children { get; } = [];
        internal List<int> ChildFolders { get; } = [];
        internal long DirectBytes { get; set; }
        internal bool Complete { get; set; } = true;
        internal int Missing { get; set; }
        internal long TotalBytes { get; set; }
    }

    private readonly Dictionary<string, int> folderIds;
    private readonly FolderNode[] folders;

    internal DirectoryIndexSnapshot(string root, IReadOnlyList<IndexedEntry> entries,
        Dictionary<string, int> folderIds, FolderNode[] folders, long fileCount, long directoryCount,
        int inaccessibleDirectoryCount, bool isComplete)
    {
        Root = root;
        Entries = entries;
        this.folderIds = folderIds;
        this.folders = folders;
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
        return GetTotalSizeNormalized(normalized);
    }

    /// <summary>Total for a path that is already normalized by the index owner.</summary>
    internal long? GetTotalSizeNormalized(string normalizedPath) =>
        folderIds.TryGetValue(normalizedPath, out int id) && folders[id].Complete ? folders[id].TotalBytes : null;

    /// <summary>True when the folder itself was fully enumerated by this index.</summary>
    public bool IsIndexedFolder(string directoryPath)
    {
        string normalized;
        try { normalized = NormalizePath(directoryPath); }
        catch (ArgumentException) { return false; }
        return IsIndexedFolderNormalized(normalized);
    }

    internal bool IsIndexedFolderNormalized(string normalizedPath) => folderIds.ContainsKey(normalizedPath);

    /// <summary>Finds recursive name matches below one indexed folder, excluding that folder.</summary>
    public List<FileEntry> Search(string scopePath, string filter, bool showHidden,
        CancellationToken cancellationToken = default)
    {
        string scope = NormalizePath(scopePath);
        if (!folderIds.TryGetValue(scope, out int scopeId))
        {
            // A scope that was not itself enumerated (for example a synthetic
            // caller) keeps the reference prefix scan.
            return SearchWithoutScopeIndex(scope, filter, showHidden, cancellationToken);
        }

        var results = new List<FileEntry>();
        var queue = new Queue<int>();
        queue.Enqueue(scopeId);
        int examined = 0;
        bool isScopeRoot = true;
        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int id = queue.Dequeue();
            FolderNode node = folders[id];
            // The scope's own hidden state is ignored; every folder below it is
            // judged only by its own hidden attribute and hidden ancestors.
            if (!isScopeRoot && !showHidden && node.SelfHidden) continue;
            foreach (IndexedEntry entry in node.Children)
            {
                if ((++examined & 2047) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                if (!showHidden && entry.SelfHidden) continue;
                results.Add(entry.ToFileEntry());
            }
            foreach (int childId in node.ChildFolders)
            {
                if (!showHidden && folders[childId].SelfHidden) continue;
                queue.Enqueue(childId);
            }
            isScopeRoot = false;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    private List<FileEntry> SearchWithoutScopeIndex(string scope, string filter, bool showHidden,
        CancellationToken cancellationToken)
    {
        string prefix = scope.EndsWith(Path.DirectorySeparatorChar) ? scope : scope + Path.DirectorySeparatorChar;
        var results = new List<FileEntry>();
        int examined = 0;
        foreach (IndexedEntry entry in Entries)
        {
            if ((++examined & 2047) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (!entry.FullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            if (!showHidden && IsHiddenWithinUnindexed(entry, scope)) continue;
            results.Add(entry.ToFileEntry());
        }
        return results;
    }

    private bool IsHiddenWithinUnindexed(IndexedEntry entry, string scope)
    {
        IndexedEntry? current = entry;
        string? parentPath = entry.ParentPath;
        while (current is not null)
        {
            if (string.Equals(current.FullPath, scope, StringComparison.OrdinalIgnoreCase)) break;
            if (current.SelfHidden) return true;
            current = parentPath is not null && folderIds.TryGetValue(parentPath, out int id) ? folders[id].Entry : null;
            parentPath = current?.ParentPath;
        }
        return false;
    }

    internal static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
}
