using System.IO;
using Avalonia.Threading;
using NKExplorer.Core;
using NKExplorer.Diagnostics;

namespace NKExplorer.UI;

internal enum DirectoryIndexOutcome
{
    Completed,
    Cancelled,
    Failed,
    Changed
}

internal sealed record DirectoryIndexResult(string Root, DirectoryIndexOutcome Outcome,
    int MissingCount, bool PointInTime, string? Message);

/// <summary>A path the app itself confirmed gone, remembered only for one cached root generation.</summary>
internal readonly record struct IndexExclusion(string FullPath, bool IsDirectory);

/// <summary>
/// Window-scoped index sessions. Only completed snapshots are published, at most
/// three roots are kept (most recent first). A watcher or file operation marks
/// a published root stale while its snapshot stays searchable until the user
/// successfully re-indexes that root.
/// </summary>
internal sealed class DirectoryIndexCache : IDisposable
{
    private const int MaximumSnapshots = 3;
    private const int ProgressIntervalMilliseconds = 200;
    private const int WatcherBufferSize = 64 * 1024;

    private readonly object stateLock = new();
    private readonly List<IndexedRoot> roots = [];
    private readonly Action<Action> post;
    private readonly Func<string, IProgress<IndexProgress>?, CancellationToken, Task<DirectoryIndexSnapshot>> build;
    private IndexJob? job;
    private DirectoryIndexResult? lastResult;
    private int generation;
    private bool disposed;

    /// <summary>Lets tests simulate a location where no change watcher can be created.</summary>
    internal static bool WatcherDisabledForTests { get; set; }

    internal DirectoryIndexCache(Action<Action>? post = null,
        Func<string, IProgress<IndexProgress>?, CancellationToken, Task<DirectoryIndexSnapshot>>? build = null)
    {
        this.post = post ?? (action => Dispatcher.UIThread.Post(action));
        this.build = build ?? ((root, progress, token) => new DirectoryIndexService().BuildAsync(root, progress, token));
    }

    internal event Action? SnapshotsChanged;
    internal event Action? StateChanged;
    internal event Action? ExclusionsChanged;

    internal bool IsRunning
    {
        get { lock (stateLock) return job is not null; }
    }

    internal string? RunningRoot
    {
        get { lock (stateLock) return job?.Root; }
    }

    internal IndexProgress? Progress
    {
        get { lock (stateLock) return job?.Progress; }
    }

    internal DirectoryIndexResult? LastResult
    {
        get { lock (stateLock) return lastResult; }
    }

    internal bool IsRunningForRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        lock (stateLock)
            return job is not null && string.Equals(job.Root, NormalizeOrNull(root), StringComparison.OrdinalIgnoreCase);
    }

    internal bool Owns(ExplorerTab tab)
    {
        lock (stateLock) return job?.Owner is { } owner && ReferenceEquals(owner, tab);
    }

    /// <summary>Starts an index or cancels the one running for the same root.</summary>
    internal void Toggle(string? root, ExplorerTab? owner)
    {
        string? normalized = NormalizeOrNull(root);
        if (normalized is null) return;

        IndexJob? current;
        lock (stateLock)
        {
            if (disposed) return;
            if (job is { } running)
            {
                if (string.Equals(running.Root, normalized, StringComparison.OrdinalIgnoreCase))
                    CancelQuietly(running);
                return;
            }
            current = new IndexJob(normalized, owner);
            job = current;
        }

        StartWatcher(current);
        DebugLog.Event("index", $"Started root={current.Root}");
        StateChanged?.Invoke();
        _ = RunAsync(current);
    }

    /// <summary>Cancels the running job when its owning tab navigates away or closes.</summary>
    internal void CancelIfOwner(ExplorerTab tab)
    {
        IndexJob? current;
        lock (stateLock) current = job;
        if (current is not null && ReferenceEquals(current.Owner, tab)) CancelQuietly(current);
    }

    private static void CancelQuietly(IndexJob job)
    {
        try { job.Cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>The nearest completed index whose root contains this folder, without reordering the cache.</summary>
    internal DirectoryIndexSnapshot? FindFor(string? directoryPath) => FindEntry(directoryPath, promote: false);

    /// <summary>
    /// The nearest completed index for an actual browse or search, moving that
    /// root to the front because eviction follows recent use.
    /// </summary>
    internal DirectoryIndexSnapshot? FindForUse(string? directoryPath) => FindEntry(directoryPath, promote: true);

    private DirectoryIndexSnapshot? FindEntry(string? directoryPath, bool promote)
    {
        string? normalized = NormalizeOrNull(directoryPath);
        if (normalized is null) return null;
        lock (stateLock)
        {
            IndexedRoot? best = FindContainingRootLocked(normalized);
            if (best is null) return null;
            if (promote && !ReferenceEquals(roots[0], best))
            {
                roots.Remove(best);
                roots.Insert(0, best);
            }
            return best.Snapshot;
        }
    }

    /// <summary>The deepest cached root containing the path. The caller holds stateLock.</summary>
    private IndexedRoot? FindContainingRootLocked(string normalized)
    {
        IndexedRoot? best = null;
        foreach (IndexedRoot root in roots)
        {
            if (!IsUnderOrEqual(normalized, root.Snapshot.Root)) continue;
            if (best is null || root.Snapshot.Root.Length > best.Snapshot.Root.Length) best = root;
        }
        return best;
    }

    internal long? GetFolderSize(string? folderPath)
    {
        string? normalized = NormalizeOrNull(folderPath);
        if (normalized is null) return null;
        lock (stateLock)
        {
            IndexedRoot? best = null;
            foreach (IndexedRoot root in roots)
            {
                if (!IsUnderOrEqual(normalized, root.Snapshot.Root)) continue;
                if (!root.Snapshot.IsIndexedFolder(normalized)) continue;
                if (best is null || root.Snapshot.Root.Length > best.Snapshot.Root.Length) best = root;
            }
            return best?.Snapshot.GetTotalSize(normalized);
        }
    }

    internal bool IsPointInTime(string? directoryPath)
    {
        string? normalized = NormalizeOrNull(directoryPath);
        if (normalized is null) return false;
        lock (stateLock) return FindContainingRootLocked(normalized)?.PointInTime == true;
    }

    /// <summary>True when the deepest cached root containing this path is marked stale.</summary>
    internal bool IsStaleFor(string? directoryPath)
    {
        string? normalized = NormalizeOrNull(directoryPath);
        if (normalized is null) return false;
        lock (stateLock) return FindContainingRootLocked(normalized)?.IsStale == true;
    }

    /// <summary>
    /// A point-in-time snapshot cannot notice changes itself, so a manual refresh
    /// marks the deepest containing such root stale while keeping it searchable.
    /// </summary>
    internal void MarkPointInTimeStale(string? directoryPath)
    {
        string? normalized = NormalizeOrNull(directoryPath);
        if (normalized is null) return;
        bool changed = false;
        lock (stateLock)
        {
            if (disposed) return;
            IndexedRoot? target = FindContainingRootLocked(normalized);
            if (target is null || !target.PointInTime) return;
            if (!target.IsStale)
            {
                target.IsStale = true;
                target.StalePosted = true;
                changed = true;
            }
        }
        if (changed) StateChanged?.Invoke();
    }

    private void StartWatcher(IndexJob current)
    {
        if (WatcherDisabledForTests)
        {
            current.WatcherUnavailable = true;
            return;
        }
        try
        {
            var watcher = new FileSystemWatcher(current.Root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite |
                               NotifyFilters.Size | NotifyFilters.Attributes,
                InternalBufferSize = WatcherBufferSize
            };
            FileSystemEventHandler changed = (_, _) => OnWatcherSignal(current);
            RenamedEventHandler renamed = (_, _) => OnWatcherSignal(current);
            ErrorEventHandler error = (_, args) =>
            {
                DebugLog.Exception("index", $"Index watcher failed root={current.Root}.", args.GetException());
                OnWatcherSignal(current);
            };
            watcher.Changed += changed;
            watcher.Created += changed;
            watcher.Deleted += changed;
            watcher.Renamed += renamed;
            watcher.Error += error;
            watcher.EnableRaisingEvents = true;
            current.Watcher = watcher;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            DebugLog.Exception("index", $"Could not watch root={current.Root}.", error);
            current.WatcherUnavailable = true;
        }
    }

    private void OnWatcherSignal(IndexJob current)
    {
        IndexedRoot target;
        lock (stateLock)
        {
            if (disposed) return;
            if (current.Published is not { } published)
            {
                if (ReferenceEquals(job, current) && !current.Finished) current.Changed = true;
                return;
            }
            // Post at most one stale transition per published root/generation.
            // The snapshot stays in the cache and watchers remain attached.
            if (!roots.Contains(published) || published.StalePosted) return;
            published.StalePosted = true;
            target = published;
        }
        post(() => MarkStale(target, target.Generation));
    }

    private async Task RunAsync(IndexJob current)
    {
        DirectoryIndexSnapshot snapshot;
        try
        {
            snapshot = await build(current.Root, new JobProgress(this, current),
                current.Cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (current.Cancellation.IsCancellationRequested)
        {
            post(() => Finish(current, DirectoryIndexOutcome.Cancelled, null, 0));
            return;
        }
        catch (Exception error)
        {
            DebugLog.Exception("index", $"Indexing failed root={current.Root}.", error);
            post(() => Finish(current, DirectoryIndexOutcome.Failed, error.Message, 0));
            return;
        }

        if (current.Cancellation.IsCancellationRequested)
        {
            post(() => Finish(current, DirectoryIndexOutcome.Cancelled, null, 0));
            return;
        }
        if (current.Changed)
        {
            post(() => Finish(current, DirectoryIndexOutcome.Changed, null, 0));
            return;
        }
        post(() => Commit(current, snapshot));
    }

    private void Finish(IndexJob current, DirectoryIndexOutcome outcome, string? message, int missingCount)
    {
        DebugLog.Event("index", $"Finished root={current.Root}, outcome={outcome}, inaccessible={missingCount}, message={message}");
        if (disposed) { current.DisposeResources(); return; }
        bool changedDuringBuild;
        lock (stateLock)
        {
            if (!ReferenceEquals(job, current)) { current.DisposeWatcher(); return; }
            changedDuringBuild = current.Changed;
            current.Finished = true;
            job = null;
            if (changedDuringBuild) MarkExistingRootStaleLocked(current.Root);
            if (outcome == DirectoryIndexOutcome.Completed && changedDuringBuild)
                outcome = DirectoryIndexOutcome.Changed;
            lastResult = new DirectoryIndexResult(current.Root, outcome, missingCount,
                current.WatcherUnavailable, message);
        }
        current.DisposeResources();
        StateChanged?.Invoke();
    }

    private void Commit(IndexJob current, DirectoryIndexSnapshot snapshot)
    {
        DebugLog.Event("index", $"Index built root={snapshot.Root}, inaccessible={snapshot.InaccessibleDirectoryCount}, changed={current.Changed}");
        if (disposed) { current.DisposeResources(); return; }
        IndexedRoot? replaced = null;
        IndexedRoot? evicted = null;
        IndexedRoot? entry = null;
        bool changed;
        lock (stateLock)
        {
            if (!ReferenceEquals(job, current)) { current.DisposeResources(); return; }
            changed = current.Changed;
            if (changed) MarkExistingRootStaleLocked(current.Root);
            if (current.Cancellation.IsCancellationRequested)
            {
                // Cancellation can arrive while this commit is already queued.
                current.Finished = true;
                job = null;
                lastResult = new DirectoryIndexResult(current.Root, DirectoryIndexOutcome.Cancelled, 0,
                    current.WatcherUnavailable, null);
            }
            else if (changed)
            {
                current.Finished = true;
                job = null;
                lastResult = new DirectoryIndexResult(current.Root, DirectoryIndexOutcome.Changed, 0,
                    current.WatcherUnavailable, null);
            }
            else
            {
                int index = roots.FindIndex(candidate =>
                    string.Equals(candidate.Snapshot.Root, snapshot.Root, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    replaced = roots[index];
                    roots.RemoveAt(index);
                }
                entry = new IndexedRoot(snapshot, current.Watcher, ++generation, current.WatcherUnavailable);
                current.Watcher = null;
                current.Published = entry;
                current.Finished = true;
                job = null;
                roots.Insert(0, entry);
                while (roots.Count > MaximumSnapshots)
                {
                    evicted = roots[^1];
                    roots.RemoveAt(roots.Count - 1);
                }
                lastResult = new DirectoryIndexResult(snapshot.Root, DirectoryIndexOutcome.Completed,
                    snapshot.InaccessibleDirectoryCount, entry.PointInTime, null);
            }
        }

        if (entry is null)
        {
            current.DisposeResources();
            StateChanged?.Invoke();
            return;
        }
        replaced?.DisposeWatcher();
        evicted?.DisposeWatcher();
        SnapshotsChanged?.Invoke();
        StateChanged?.Invoke();
    }

    /// <summary>Marks a root stale without dropping its snapshot or search results.</summary>
    private void MarkStale(IndexedRoot entry, int entryGeneration)
    {
        if (disposed) return;
        bool changed = false;
        lock (stateLock)
        {
            if (!roots.Contains(entry) || entry.Generation != entryGeneration) return;
            if (!entry.IsStale)
            {
                entry.IsStale = true;
                changed = true;
            }
        }
        if (changed) StateChanged?.Invoke();
    }

    /// <summary>Marks the previous snapshot for this root stale; the caller holds stateLock.</summary>
    private void MarkExistingRootStaleLocked(string root)
    {
        foreach (IndexedRoot existing in roots)
        {
            if (!string.Equals(existing.Snapshot.Root, root, StringComparison.OrdinalIgnoreCase)) continue;
            existing.IsStale = true;
            existing.StalePosted = true;
        }
    }

    /// <summary>
    /// Marks every cached root containing a path the app actually changed, and
    /// flags a running build below that path. No snapshot is dropped and no
    /// search is re-run; unrelated sibling roots stay fresh.
    /// </summary>
    internal void MarkPathsChanged(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var normalizedPaths = new List<string>();
        foreach (string path in paths)
        {
            string? normalized = NormalizeOrNull(path);
            if (normalized is not null) normalizedPaths.Add(normalized);
        }
        if (normalizedPaths.Count == 0) return;

        bool stateChanged = false;
        lock (stateLock)
        {
            if (disposed) return;
            foreach (string path in normalizedPaths)
            {
                foreach (IndexedRoot root in roots)
                {
                    if (!IsUnderOrEqual(path, root.Snapshot.Root) || root.IsStale) continue;
                    root.IsStale = true;
                    root.StalePosted = true;
                    stateChanged = true;
                }
                if (job is { Finished: false } running && IsUnderOrEqual(path, running.Root))
                    running.Changed = true;
            }
        }
        if (stateChanged) StateChanged?.Invoke();
    }

    /// <summary>
    /// Remembers a path the app confirmed vanished for every cached root generation
    /// containing it. Folder exclusions also hide descendants in stale search results.
    /// </summary>
    internal bool ExcludeIndexPath(string path, bool isDirectory)
    {
        string? normalized = NormalizeOrNull(path);
        if (normalized is null) return false;
        bool changed = false;
        lock (stateLock)
        {
            if (disposed) return false;
            foreach (IndexedRoot root in roots)
            {
                if (!IsUnderOrEqual(normalized, root.Snapshot.Root)) continue;
                if (root.Exclusions.TryGetValue(normalized, out IndexExclusion existing) &&
                    existing.IsDirectory == isDirectory) continue;
                root.Exclusions[normalized] = new IndexExclusion(normalized, isDirectory);
                changed = true;
            }
        }
        if (changed) ExclusionsChanged?.Invoke();
        return changed;
    }

    /// <summary>Removes an exclusion when an item returns. Folder restoration also clears descendants.</summary>
    internal bool UnexcludeIndexPath(string path, bool includeDescendants = false)
    {
        string? normalized = NormalizeOrNull(path);
        if (normalized is null) return false;
        bool changed = false;
        lock (stateLock)
        {
            if (disposed) return false;
            foreach (IndexedRoot root in roots)
            {
                string[] keys = root.Exclusions.Keys.Where(existing =>
                        string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase) ||
                        (includeDescendants && IsUnderOrEqual(existing, normalized, strict: true)))
                    .ToArray();
                foreach (string key in keys)
                {
                    root.Exclusions.Remove(key);
                    changed = true;
                }
            }
        }
        if (changed) ExclusionsChanged?.Invoke();
        return changed;
    }

    internal static bool IsExcluded(string entryPath, IReadOnlyList<IndexExclusion> exclusions)
    {
        foreach (IndexExclusion exclusion in exclusions)
        {
            if (string.Equals(entryPath, exclusion.FullPath, StringComparison.OrdinalIgnoreCase)) return true;
            if (exclusion.IsDirectory && IsUnderOrEqual(entryPath, exclusion.FullPath)) return true;
        }
        return false;
    }

    private void ReportProgress(IndexJob current, IndexProgress progress)
    {
        lock (stateLock)
        {
            if (!ReferenceEquals(job, current)) return;
            long now = Environment.TickCount64;
            if (now - current.LastProgressTicks < ProgressIntervalMilliseconds) return;
            current.LastProgressTicks = now;
            current.Progress = progress;
        }
        post(() =>
        {
            if (disposed) return;
            lock (stateLock)
            {
                if (!ReferenceEquals(job, current)) return;
            }
            StateChanged?.Invoke();
        });
    }

    /// <summary>
    /// Captures the completed snapshots relevant to one view (containing or below
    /// the current folder) under a single lock. Folder-size lookups made later
    /// never take the cache lock and still honor the deepest independently
    /// indexed folder, matching GetFolderSize's nearest-root rule.
    /// </summary>
    internal FolderSizeLookup CaptureFolderSizeLookup(string? directoryPath)
    {
        string? normalized = NormalizeOrNull(directoryPath);
        if (normalized is null) return FolderSizeLookup.Empty;
        lock (stateLock)
        {
            var snapshots = new List<DirectoryIndexSnapshot>();
            IndexExclusion[] currentExclusions = [];
            DirectoryIndexSnapshot? current = null;
            foreach (IndexedRoot root in roots)
            {
                DirectoryIndexSnapshot snapshot = root.Snapshot;
                if (IsUnderOrEqual(snapshot.Root, normalized) || IsUnderOrEqual(normalized, snapshot.Root))
                    snapshots.Add(snapshot);
                if (!IsUnderOrEqual(normalized, snapshot.Root)) continue;
                if (current is not null && snapshot.Root.Length <= current.Root.Length) continue;
                current = snapshot;
                currentExclusions = root.Exclusions.Values.ToArray();
            }
            return new FolderSizeLookup(normalized, snapshots, currentExclusions);
        }
    }

    internal sealed class FolderSizeLookup
    {
        internal static readonly FolderSizeLookup Empty = new(null, []);
        private readonly string? currentPath;
        private readonly DirectoryIndexSnapshot[] snapshots;

        internal FolderSizeLookup(string? currentPath, IEnumerable<DirectoryIndexSnapshot> snapshots,
            IReadOnlyList<IndexExclusion>? currentExclusions = null)
        {
            this.currentPath = currentPath;
            this.snapshots = snapshots.ToArray();
            CurrentExclusions = currentExclusions ?? [];
            Current = null;
            if (currentPath is null) return;
            foreach (DirectoryIndexSnapshot snapshot in this.snapshots)
            {
                if (!IsUnderOrEqual(currentPath, snapshot.Root)) continue;
                if (Current is null || snapshot.Root.Length > Current.Root.Length) Current = snapshot;
            }
        }

        internal DirectoryIndexSnapshot? Current { get; }
        /// <summary>Immutable copy of the current root's exclusions, safe to use on a background thread.</summary>
        internal IReadOnlyList<IndexExclusion> CurrentExclusions { get; }
        internal bool HasSnapshots => snapshots.Length > 0;

        internal long? GetTotalSize(string folderPath)
        {
            string normalized;
            try { normalized = DirectoryIndexSnapshot.NormalizePath(folderPath); }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            { return null; }
            DirectoryIndexSnapshot? best = null;
            foreach (DirectoryIndexSnapshot snapshot in snapshots)
            {
                if (!IsUnderOrEqual(normalized, snapshot.Root)) continue;
                if (!snapshot.IsIndexedFolderNormalized(normalized)) continue;
                if (best is null || snapshot.Root.Length > best.Root.Length) best = snapshot;
            }
            return best?.GetTotalSizeNormalized(normalized);
        }
    }

    private static string? NormalizeOrNull(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return DirectoryIndexSnapshot.NormalizePath(path); }
        catch (ArgumentException) { return null; }
    }

    internal static bool IsUnderOrEqual(string path, string root)
    {
        return IsUnderOrEqual(path, root, strict: false);
    }

    internal static bool IsUnderOrEqual(string path, string root, bool strict)
    {
        if (!strict && string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        IndexJob? running;
        List<IndexedRoot> snapshotRoots;
        lock (stateLock)
        {
            if (disposed) return;
            disposed = true;
            running = job;
            job = null;
            snapshotRoots = [.. roots];
            roots.Clear();
        }
        if (running is not null)
        {
            CancelQuietly(running);
            running.DisposeResources();
        }
        foreach (IndexedRoot root in snapshotRoots) root.DisposeWatcher();
    }

    private sealed class JobProgress(DirectoryIndexCache cache, IndexJob current) : IProgress<IndexProgress>
    {
        public void Report(IndexProgress value) => cache.ReportProgress(current, value);
    }

    private sealed class IndexJob(string root, ExplorerTab? owner)
    {
        internal string Root { get; } = root;
        internal ExplorerTab? Owner { get; } = owner;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal FileSystemWatcher? Watcher { get; set; }
        internal IndexedRoot? Published { get; set; }
        internal IndexProgress? Progress { get; set; }
        internal long LastProgressTicks { get; set; }
        internal bool WatcherUnavailable { get; set; }
        internal bool Changed { get; set; }
        internal bool Finished { get; set; }

        internal void DisposeWatcher()
        {
            FileSystemWatcher? watcher = Watcher;
            Watcher = null;
            if (watcher is null) return;
            try { watcher.EnableRaisingEvents = false; } catch (ObjectDisposedException) { }
            watcher.Dispose();
        }

        /// <summary>Releases the watcher and cancellation source once the job has definitively settled.</summary>
        internal void DisposeResources()
        {
            DisposeWatcher();
            try { Cancellation.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private sealed class IndexedRoot(DirectoryIndexSnapshot snapshot, FileSystemWatcher? watcher,
        int generation, bool pointInTime)
    {
        internal DirectoryIndexSnapshot Snapshot { get; } = snapshot;
        internal FileSystemWatcher? Watcher { get; private set; } = watcher;
        internal int Generation { get; } = generation;
        internal bool PointInTime { get; } = pointInTime;
        internal bool IsStale { get; set; }
        internal bool StalePosted { get; set; }
        internal Dictionary<string, IndexExclusion> Exclusions { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal void DisposeWatcher()
        {
            FileSystemWatcher? current = Watcher;
            Watcher = null;
            if (current is null) return;
            try { current.EnableRaisingEvents = false; } catch (ObjectDisposedException) { }
            current.Dispose();
        }
    }
}
