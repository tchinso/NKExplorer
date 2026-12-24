using System.IO;

namespace NKExplorer.Core;

/// <summary>Per-folder data filled while the ordinary enumerator walks its queue.</summary>
internal sealed class IndexFolderProgress
{
    internal bool DirectComplete { get; set; } = true;
    internal int MissingDirect { get; set; }
    internal long DirectBytes { get; set; }
    internal bool Scanned { get; set; }
}

/// <summary>
/// Builds an explicit, recursive index of one folder tree on a background task.
/// Traversal uses an explicit queue, never one task per folder, and follows no
/// reparse points; an unreadable child folder makes its totals incomplete.
/// </summary>
public sealed class DirectoryIndexService
{
    private readonly Func<string, CancellationToken, IReadOnlyList<FileEntry>> reader;
    private readonly Func<string, INtfsVolumeProvider?>? volumeProviderFactory;
    private readonly IIndexClock clock;
    private readonly bool usesDefaultReader;

    public DirectoryIndexService() : this(DefaultReader, CreateNativeVolumeProvider, new StopwatchIndexClock(), true) { }

    /// <summary>Replaces directory enumeration for deterministic tests; no volume access occurs.</summary>
    internal DirectoryIndexService(Func<string, CancellationToken, IReadOnlyList<FileEntry>> reader)
        : this(reader, null, new StopwatchIndexClock()) { }

    /// <summary>Injects an optional volume provider and clock; a null provider never probes a volume.</summary>
    internal DirectoryIndexService(Func<string, CancellationToken, IReadOnlyList<FileEntry>> reader,
        Func<string, INtfsVolumeProvider?>? volumeProviderFactory, IIndexClock clock, bool usesDefaultReader = false)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(clock);
        this.reader = reader;
        this.volumeProviderFactory = volumeProviderFactory;
        this.clock = clock;
        this.usesDefaultReader = usesDefaultReader;
    }

    public Task<DirectoryIndexSnapshot> BuildAsync(string root, IProgress<IndexProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        return Task.Run(() => Build(root, progress, cancellationToken), cancellationToken);
    }

    internal static IReadOnlyList<FileEntry> DefaultReader(string directoryPath, CancellationToken cancellationToken) =>
        DirectoryListingService.ReadEntries(directoryPath,
            new DirectoryQuery { ShowHidden = true, SkipSort = true }, cancellationToken);

    private static INtfsVolumeProvider? CreateNativeVolumeProvider(string root)
    {
        INtfsVolumeSession? session = NtfsVolumeSession.TryOpen(root);
        return session is null ? null : new NtfsVolumeIndexReader(session, new StopwatchIndexClock());
    }

    private DirectoryIndexSnapshot Build(string inputRoot, IProgress<IndexProgress>? progress,
        CancellationToken cancellationToken)
    {
        string root = DirectoryIndexSnapshot.NormalizePath(inputRoot);
        var entries = new List<IndexedEntry>();
        var entriesByPath = new Dictionary<string, IndexedEntry>(StringComparer.OrdinalIgnoreCase);
        var progressByPath = new Dictionary<string, IndexFolderProgress>(StringComparer.OrdinalIgnoreCase);
        var scannedEntries = new List<IndexedEntry?>();
        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((root, 0));
        var accessibleKnown = new List<string>();
        long fileCount = 0;
        long directoryCount = 0;
        long bytes = 0;
        long entriesDiscovered = 0;
        bool volumeAttempted = false;
        int degree = DefaultParallelDegree(root);

        void ProcessFolder(string path, int depth, IReadOnlyList<FileEntry>? children, Exception? error)
        {
            if (children is null)
            {
                if (error is OperationCanceledException) throw error;
                if (depth == 0) throw error ?? new IOException("루트 폴더를 읽을 수 없습니다.");
                // The parent's folder entry stays; the aggregate step marks it incomplete.
                return;
            }
            var folder = new IndexFolderProgress();
            progressByPath[path] = folder;
            scannedEntries.Add(depth == 0 ? null : entriesByPath.GetValueOrDefault(path));
            accessibleKnown.Add(path);
            directoryCount++;

            foreach (FileEntry child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string fullPath = Path.TrimEndingDirectorySeparator(child.FullPath);
                var indexed = new IndexedEntry(child.Name, fullPath, child.IsDirectory, child.Length,
                    child.LastWriteTime, child.Attributes, depth + 1, path, IsHidden(child));
                if (!entriesByPath.TryAdd(fullPath, indexed)) continue;
                entries.Add(indexed);
                entriesDiscovered++;

                if (child.IsDirectory)
                {
                    if ((child.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (progressByPath.ContainsKey(fullPath)) continue;
                    pending.Enqueue((fullPath, depth + 1));
                }
                else
                {
                    // Byte totals and overflow are computed once by IndexScanBuilder.
                    fileCount++;
                    bytes = unchecked(bytes + child.Length);
                }
            }
            progress?.Report(new IndexProgress(fileCount, directoryCount, bytes));
        }

        IndexedScan? TryProbeVolume()
        {
            if (volumeAttempted || volumeProviderFactory is null) return null;
            var measurement = new IndexMeasurement((int)directoryCount, fileCount, entriesDiscovered,
                pending.Count, clock.ElapsedMilliseconds);
            if (!IndexStrategy.ShouldProbe(measurement)) return null;
            volumeAttempted = true;
            return TryAccelerate(root, measurement, entries, entriesByPath, accessibleKnown, progress, cancellationToken);
        }

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Only the default reader on a local fixed drive uses a bounded batch.
            // Results are still merged strictly in queue order, so traversal and
            // every resulting total stay identical to the serial path.
            if (degree > 1 && pending.Count >= 16)
            {
                int batchCount = Math.Min(degree, pending.Count);
                var batch = new (string Path, int Depth)[batchCount];
                for (int index = 0; index < batchCount; index++) batch[index] = pending.Dequeue();
                var results = new IReadOnlyList<FileEntry>?[batchCount];
                var errors = new Exception?[batchCount];
                var options = new ParallelOptions { MaxDegreeOfParallelism = batchCount, CancellationToken = cancellationToken };
                Parallel.For(0, batchCount, options, index =>
                {
                    try { results[index] = reader(batch[index].Path, cancellationToken); }
                    catch (OperationCanceledException canceled) { errors[index] = canceled; }
                    catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or
                        System.Security.SecurityException) { errors[index] = exception; }
                });
                for (int index = 0; index < batchCount; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ProcessFolder(batch[index].Path, batch[index].Depth, results[index], errors[index]);
                }
                IndexedScan? candidateAfterBatch = TryProbeVolume();
                if (candidateAfterBatch is not null)
                    return IndexScanBuilder.Build(root, candidateAfterBatch, cancellationToken);
                continue;
            }

            (string path, int depth) = pending.Dequeue();
            IReadOnlyList<FileEntry>? children;
            Exception? failure = null;
            try { children = reader(path, cancellationToken); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or
                System.Security.SecurityException)
            {
                children = null;
                failure = error;
            }
            ProcessFolder(path, depth, children, failure);
            IndexedScan? candidate = TryProbeVolume();
            if (candidate is not null)
                return IndexScanBuilder.Build(root, candidate, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var data = new IndexedScan
        {
            Root = root,
            Entries = entries,
            EntriesByPath = entriesByPath,
            ScannedDirectories = scannedEntries
        };
        foreach ((string path, IndexFolderProgress folder) in progressByPath)
        {
            data.MissingDirectChildren[path] = folder.MissingDirect;
            if (!folder.DirectComplete) data.IncompleteDirectories.Add(path);
        }
        return IndexScanBuilder.Build(root, data, cancellationToken);
    }

    /// <summary>The bounded enumeration degree for the default reader on a local fixed drive.</summary>
    private int DefaultParallelDegree(string root)
    {
        if (!usesDefaultReader || volumeProviderFactory is null) return 1;
        try
        {
            string? rootPath = Path.GetPathRoot(root);
            if (string.IsNullOrEmpty(rootPath)) return 1;
            return new DriveInfo(rootPath).DriveType == DriveType.Fixed ? 2 : 1;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException
            or NotSupportedException)
        {
            return 1;
        }
    }

    private IndexedScan? TryAccelerate(string root, in IndexMeasurement measurement,
        List<IndexedEntry> entries, Dictionary<string, IndexedEntry> entriesByPath,
        List<string> accessibleKnown, IProgress<IndexProgress>? progress, CancellationToken cancellationToken)
    {
        INtfsVolumeProvider? provider = volumeProviderFactory!(root);
        if (provider is null) return null;
        long headroom = IndexStrategy.AvailableManagedHeadroomBytes(
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, GC.GetTotalMemory(false));
        long retainedOrdinary = RetainedOrdinaryBytes(entries.Count, accessibleKnown.Count);
        try
        {
            return provider.TryBuild(root, measurement, accessibleKnown, headroom, retainedOrdinary,
                progress, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // A capability or native failure leaves the ordinary queue in charge.
            return null;
        }
        finally
        {
            // The provider owns the native volume session; release it on every exit.
            (provider as IDisposable)?.Dispose();
        }
    }

    private static long RetainedOrdinaryBytes(int entryCount, int directoryCount)
    {
        // Conservative approximation of the ordinary state that stays alive while
        // the optional candidate is built; the candidate's own estimate is separate.
        const long perEntry = 240;
        const long perFolder = 160;
        return entryCount * perEntry + directoryCount * perFolder;
    }

    private static bool IsHidden(FileEntry entry) =>
        (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 ||
        (entry.Name.Length > 0 && entry.Name[0] == '.');
}

/// <summary>Plain collected data handed from a traversal to the shared snapshot builder.</summary>
internal sealed class IndexedScan
{
    internal string Root { get; init; } = string.Empty;
    internal List<IndexedEntry> Entries { get; init; } = [];
    internal Dictionary<string, IndexedEntry> EntriesByPath { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Successfully enumerated folders; null stands for the root.</summary>
    internal List<IndexedEntry?> ScannedDirectories { get; init; } = [];
    internal HashSet<string> IncompleteDirectories { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, int> MissingDirectChildren { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    internal bool TryAdd(IndexedEntry entry)
    {
        if (!EntriesByPath.TryAdd(entry.FullPath, entry)) return false;
        Entries.Add(entry);
        return true;
    }
}

/// <summary>Snapshot construction: folder hierarchy, bottom-up totals and scoped search support.</summary>
internal static class IndexScanBuilder
{
    internal static DirectoryIndexSnapshot Build(string root, IndexedScan data, CancellationToken cancellationToken)
    {
        string normalizedRoot = DirectoryIndexSnapshot.NormalizePath(root);
        var folderIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var folders = new List<DirectoryIndexSnapshot.FolderNode>(Math.Max(1, data.ScannedDirectories.Count));
        folderIds[normalizedRoot] = 0;
        folders.Add(new DirectoryIndexSnapshot.FolderNode(normalizedRoot, -1, null, false));
        foreach (IndexedEntry? entry in data.ScannedDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is null) continue;
            string path = Path.TrimEndingDirectorySeparator(entry.FullPath);
            if (path.Length == 0 || folderIds.ContainsKey(path)) continue;
            string parentPath = entry.ParentPath is { Length: > 0 } parent && !string.IsNullOrEmpty(parent)
                ? Path.TrimEndingDirectorySeparator(parent) : normalizedRoot;
            int parentId = folderIds.TryGetValue(parentPath, out int found) ? found : 0;
            var node = new DirectoryIndexSnapshot.FolderNode(path, parentId, entry, entry.SelfHidden)
            {
                Hidden = entry.SelfHidden || folders[parentId].Hidden,
                Complete = !data.IncompleteDirectories.Contains(path),
                Missing = data.MissingDirectChildren.TryGetValue(path, out int missing) ? missing : 0
            };
            folderIds[path] = folders.Count;
            folders.Add(node);
            folders[parentId].ChildFolders.Add(folders.Count - 1);
        }

        int walked = 0;
        long fileCount = 0;
        foreach (IndexedEntry entry in data.Entries)
        {
            if ((++walked & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (!entry.IsDirectory) fileCount++;
            if (entry.ParentPath is not { } rawParent) continue;
            string parentPath = Path.TrimEndingDirectorySeparator(rawParent);
            if (!folderIds.TryGetValue(parentPath, out int parentId)) continue;
            DirectoryIndexSnapshot.FolderNode parent = folders[parentId];
            parent.Children.Add(entry);
            if (entry.IsDirectory)
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (!folderIds.ContainsKey(entry.FullPath))
                {
                    // A traversable folder that was never enumerated makes its parent incomplete.
                    parent.Complete = false;
                    parent.Missing = parent.Missing == int.MaxValue ? int.MaxValue : parent.Missing + 1;
                }
            }
            else
            {
                try { parent.TotalBytes = checked(parent.TotalBytes + entry.Length); }
                catch (OverflowException)
                {
                    parent.Complete = false;
                    parent.Missing = Math.Max(1, parent.Missing);
                    parent.TotalBytes = 0;
                }
            }
        }

        // Process folders deepest-first (BFS scan order reversed) and fold each total into its parent.
        for (int id = folders.Count - 1; id > 0; id--)
        {
            if ((id & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            DirectoryIndexSnapshot.FolderNode node = folders[id];
            DirectoryIndexSnapshot.FolderNode parent = folders[node.Parent];
            try { parent.TotalBytes = checked(parent.TotalBytes + node.TotalBytes); }
            catch (OverflowException)
            {
                parent.Complete = false;
                parent.Missing = Math.Max(1, parent.Missing);
                parent.TotalBytes = 0;
            }
            if (!node.Complete) parent.Complete = false;
            long missing = (long)parent.Missing + node.Missing;
            parent.Missing = missing > int.MaxValue ? int.MaxValue : (int)missing;
        }

        cancellationToken.ThrowIfCancellationRequested();
        DirectoryIndexSnapshot.FolderNode rootNode = folders[0];
        return new DirectoryIndexSnapshot(normalizedRoot, data.Entries, folderIds, folders.ToArray(),
            fileCount, folders.Count, rootNode.Missing, rootNode.Complete);
    }
}