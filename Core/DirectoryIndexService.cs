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

    public DirectoryIndexService() : this(DefaultReader, CreateNativeVolumeProvider, new StopwatchIndexClock()) { }

    /// <summary>Replaces directory enumeration for deterministic tests; no volume access occurs.</summary>
    internal DirectoryIndexService(Func<string, CancellationToken, IReadOnlyList<FileEntry>> reader)
        : this(reader, null, new StopwatchIndexClock()) { }

    /// <summary>Injects an optional volume provider and clock; a null provider never probes a volume.</summary>
    internal DirectoryIndexService(Func<string, CancellationToken, IReadOnlyList<FileEntry>> reader,
        Func<string, INtfsVolumeProvider?>? volumeProviderFactory, IIndexClock clock)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(clock);
        this.reader = reader;
        this.volumeProviderFactory = volumeProviderFactory;
        this.clock = clock;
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

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string path, int depth) = pending.Dequeue();
            IReadOnlyList<FileEntry> children;
            try
            {
                children = reader(path, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or
                System.Security.SecurityException)
            {
                if (depth == 0) throw;
                // The parent's folder entry stays; the aggregate step sees no scanned
                // state for this path and marks the parent's total incomplete.
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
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
                    try
                    {
                        folder.DirectBytes = checked(folder.DirectBytes + child.Length);
                    }
                    catch (OverflowException)
                    {
                        // An unrepresentable total must not turn into an exact size.
                        folder.DirectComplete = false;
                        folder.MissingDirect = Math.Max(1, folder.MissingDirect);
                    }
                    fileCount++;
                    bytes = unchecked(bytes + child.Length);
                }
            }

            progress?.Report(new IndexProgress(fileCount, directoryCount, bytes));

            // The optional volume route is probed at most once per explicit build,
            // only after an ordinary directory enumeration completed.
            if (!volumeAttempted && volumeProviderFactory is not null)
            {
                var measurement = new IndexMeasurement((int)directoryCount, fileCount, entriesDiscovered,
                    pending.Count, clock.ElapsedMilliseconds);
                if (IndexStrategy.ShouldProbe(measurement))
                {
                    volumeAttempted = true;
                    IndexedScan? candidate = TryAccelerate(root, measurement, entries, entriesByPath,
                        accessibleKnown, progress, cancellationToken);
                    if (candidate is not null)
                        return IndexScanBuilder.Build(root, candidate, cancellationToken);
                }
            }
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

/// <summary>Shared reverse aggregation and snapshot construction for both traversal routes.</summary>
internal static class IndexScanBuilder
{
    private readonly record struct FolderState(long Bytes, bool Complete, int Missing, int Depth);

    internal static DirectoryIndexSnapshot Build(string root, IndexedScan data, CancellationToken cancellationToken)
    {
        // Successfully enumerated folders and the incomplete markers attached to them.
        var scanned = new Dictionary<string, (bool Complete, int Missing, int Depth)>(StringComparer.OrdinalIgnoreCase);
        foreach (IndexedEntry? folder in data.ScannedDirectories)
        {
            string path = folder?.FullPath ?? root;
            int depth = folder?.Depth ?? 0;
            scanned[path] = (
                !data.IncompleteDirectories.Contains(path),
                data.MissingDirectChildren.TryGetValue(path, out int missing) ? missing : 0,
                depth);
        }

        var directBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var childDirectories = new Dictionary<string, List<IndexedEntry>>(StringComparer.OrdinalIgnoreCase);
        int walk = 0;
        foreach (IndexedEntry entry in data.Entries)
        {
            if ((++walk & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (entry.ParentPath is not { } parent || !scanned.ContainsKey(parent)) continue;
            if (entry.IsDirectory)
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (!childDirectories.TryGetValue(parent, out List<IndexedEntry>? list))
                    childDirectories[parent] = list = [];
                list.Add(entry);
            }
            else
            {
                directBytes.TryGetValue(parent, out long current);
                try
                {
                    directBytes[parent] = checked(current + entry.Length);
                }
                catch (OverflowException)
                {
                    var state = scanned[parent];
                    scanned[parent] = (false, Math.Max(1, state.Missing), state.Depth);
                }
            }
        }

        var states = new Dictionary<string, FolderState>(StringComparer.OrdinalIgnoreCase);
        int processed = 0;
        foreach ((string path, (bool complete, int missing, int depth)) in scanned
                     .OrderByDescending(pair => pair.Value.Depth))
        {
            if ((++processed & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            long total = directBytes.TryGetValue(path, out long direct) ? direct : 0;
            bool isComplete = complete;
            int missingCount = missing;
            if (childDirectories.TryGetValue(path, out List<IndexedEntry>? dirs))
            {
                foreach (IndexedEntry child in dirs)
                {
                    if (!states.TryGetValue(child.FullPath, out FolderState childState))
                    {
                        // A traversable child folder was not enumerated: incomplete.
                        isComplete = false;
                        missingCount++;
                        total = 0;
                        continue;
                    }
                    try
                    {
                        total = checked(total + childState.Bytes);
                    }
                    catch (OverflowException)
                    {
                        isComplete = false;
                        missingCount = Math.Max(1, missingCount);
                        total = 0;
                    }
                    if (!childState.Complete) isComplete = false;
                    missingCount += childState.Missing;
                }
            }
            states[path] = new FolderState(total, isComplete, missingCount, depth);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var totals = new Dictionary<string, DirectoryIndexSnapshot.FolderTotal>(StringComparer.OrdinalIgnoreCase);
        int built = 0;
        foreach ((string path, FolderState state) in states)
        {
            if ((++built & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            totals[path] = new DirectoryIndexSnapshot.FolderTotal(state.Bytes, state.Complete);
        }
        var indexedFolders = new HashSet<string>(scanned.Keys, StringComparer.OrdinalIgnoreCase);
        FolderState rootState = states.TryGetValue(root, out FolderState value) ? value : new FolderState(0, false, 1, 0);
        long fileCount = data.Entries.LongCount(entry => !entry.IsDirectory);
        long directoryCount = scanned.Count;
        return new DirectoryIndexSnapshot(root, data.Entries, data.EntriesByPath, totals, indexedFolders,
            fileCount, directoryCount, rootState.Missing, rootState.Complete);
    }
}
