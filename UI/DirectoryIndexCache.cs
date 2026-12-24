using System.IO;
using Avalonia.Threading;
using NKExplorer.Core;

namespace NKExplorer.UI;

internal enum DirectoryIndexOutcome
{
    Completed,
    Cancelled,
    Failed,
    Changed,
    Invalidated
}

internal sealed record DirectoryIndexResult(string Root, DirectoryIndexOutcome Outcome,
    int MissingCount, bool PointInTime, string? Message);

/// <summary>
/// Window-scoped index sessions. Only completed snapshots are published, at most
/// three roots are kept (most recent first), and a watcher invalidates a
/// published root as soon as anything below it changes.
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
    private string? lastInvalidatedRoot;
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

    internal string? LastInvalidatedRoot
    {
        get { lock (stateLock) return lastInvalidatedRoot; }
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
            lastInvalidatedRoot = string.Equals(lastInvalidatedRoot, normalized, StringComparison.OrdinalIgnoreCase)
                ? null : lastInvalidatedRoot;
        }

        StartWatcher(current);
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
            IndexedRoot? best = null;
            foreach (IndexedRoot root in roots)
            {
                if (!IsUnderOrEqual(normalized, root.Snapshot.Root)) continue;
                if (best is null || root.Snapshot.Root.Length > best.Snapshot.Root.Length) best = root;
            }
            if (best is null) return null;
            if (promote && !ReferenceEquals(roots[0], best))
            {
                roots.Remove(best);
                roots.Insert(0, best);
            }
            return best.Snapshot;
        }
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
        lock (stateLock)
        {
            foreach (IndexedRoot root in roots)
                if (root.PointInTime && IsUnderOrEqual(normalized, root.Snapshot.Root)) return true;
        }
        return false;
    }

    /// <summary>A point-in-time snapshot cannot notice changes, so a manual refresh drops it.</summary>
    internal void InvalidatePointInTime(string? directoryPath)
    {
        string? normalized = NormalizeOrNull(directoryPath);
        if (normalized is null) return;
        IndexedRoot? target = null;
        lock (stateLock)
        {
            foreach (IndexedRoot root in roots)
            {
                if (!root.PointInTime || !IsUnderOrEqual(normalized, root.Snapshot.Root)) continue;
                if (target is null || root.Snapshot.Root.Length > target.Snapshot.Root.Length) target = root;
            }
            if (target is null) return;
            roots.Remove(target);
            lastInvalidatedRoot = target.Snapshot.Root;
            lastResult = new DirectoryIndexResult(target.Snapshot.Root, DirectoryIndexOutcome.Invalidated,
                0, true, null);
        }
        target.DisposeWatcher();
        SnapshotsChanged?.Invoke();
        StateChanged?.Invoke();
    }

    /// <summary>True when a completed index was dropped by a change below this path.</summary>
    internal bool WasInvalidatedUnder(string? directoryPath)
    {
        string? normalized = NormalizeOrNull(directoryPath);
        if (normalized is null) return false;
        lock (stateLock)
            return lastInvalidatedRoot is { } invalidated && IsUnderOrEqual(normalized, invalidated);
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
            ErrorEventHandler error = (_, _) => OnWatcherSignal(current);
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
            current.WatcherUnavailable = true;
        }
    }

    private void OnWatcherSignal(IndexJob current)
    {
        IndexedRoot? published;
        lock (stateLock)
        {
            if (disposed) return;
            if (current.Published is { } entry)
                published = entry;
            else
            {
                if (ReferenceEquals(job, current)) current.Changed = true;
                return;
            }
        }
        post(() => Invalidate(published, published.Generation));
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
        if (disposed) { current.DisposeResources(); return; }
        bool changedDuringBuild;
        lock (stateLock)
        {
            if (!ReferenceEquals(job, current)) { current.DisposeWatcher(); return; }
            changedDuringBuild = current.Changed;
            current.Finished = true;
            job = null;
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
        if (disposed) { current.DisposeResources(); return; }
        IndexedRoot? replaced = null;
        IndexedRoot? evicted = null;
        IndexedRoot? entry = null;
        bool changed;
        lock (stateLock)
        {
            if (!ReferenceEquals(job, current)) { current.DisposeResources(); return; }
            changed = current.Changed;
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
                lastInvalidatedRoot = string.Equals(lastInvalidatedRoot, snapshot.Root, StringComparison.OrdinalIgnoreCase)
                    ? null : lastInvalidatedRoot;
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

    private void Invalidate(IndexedRoot entry, int entryGeneration)
    {
        if (disposed) return;
        IndexedRoot? removed = null;
        lock (stateLock)
        {
            int index = roots.IndexOf(entry);
            if (index < 0 || entry.Generation != entryGeneration) return;
            roots.RemoveAt(index);
            removed = entry;
            lastInvalidatedRoot = entry.Snapshot.Root;
            lastResult = new DirectoryIndexResult(entry.Snapshot.Root, DirectoryIndexOutcome.Invalidated,
                0, entry.PointInTime, null);
        }
        removed.DisposeWatcher();
        SnapshotsChanged?.Invoke();
        StateChanged?.Invoke();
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
            foreach (IndexedRoot root in roots)
            {
                DirectoryIndexSnapshot snapshot = root.Snapshot;
                if (IsUnderOrEqual(snapshot.Root, normalized) || IsUnderOrEqual(normalized, snapshot.Root))
                    snapshots.Add(snapshot);
            }
            return new FolderSizeLookup(normalized, snapshots);
        }
    }

    internal sealed class FolderSizeLookup
    {
        internal static readonly FolderSizeLookup Empty = new(null, []);
        private readonly string? currentPath;
        private readonly DirectoryIndexSnapshot[] snapshots;

        internal FolderSizeLookup(string? currentPath, IEnumerable<DirectoryIndexSnapshot> snapshots)
        {
            this.currentPath = currentPath;
            this.snapshots = snapshots.ToArray();
            Current = null;
            if (currentPath is null) return;
            foreach (DirectoryIndexSnapshot snapshot in this.snapshots)
            {
                if (!IsUnderOrEqual(currentPath, snapshot.Root)) continue;
                if (Current is null || snapshot.Root.Length > Current.Root.Length) Current = snapshot;
            }
        }

        internal DirectoryIndexSnapshot? Current { get; }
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
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) return true;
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
