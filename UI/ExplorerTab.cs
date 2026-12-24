using Avalonia.Threading;
using NKExplorer.Core;

namespace NKExplorer.UI;

/// <summary>Owns one tab's folder, history, filtering and watchers, independent of any window.</summary>
internal sealed class ExplorerTab : IDisposable
{
    private readonly DirectoryListingService listing = new();
    private readonly PreviewImageCache cache;
    private readonly DirectoryIndexCache? indexCache;
    private readonly List<string> history = [];
    private readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly Action<Action> post;
    private readonly Func<string, bool>? isRecentFolder;
    private bool longPathsEnabled;
    private CancellationTokenSource? loadCancellation;
    private CancellationTokenSource? viewCancellation;
    private FileSystemWatcher? watcher;
    private List<FileEntry> allEntries = [];
    private List<EntryPreview> visibleEntries = [];
    private int historyIndex = -1;
    private int viewVersion;
    private int watcherVersion;
    private int sortColumn;
    private bool descending;
    private bool showHidden;
    private bool tileView;
    private bool collectingMetadata;
    private bool closing;

    public ExplorerTab(bool showHiddenFiles, Action<Action> post, double renderScale = 1,
        DirectoryIndexCache? indexCache = null, Func<string, bool>? isRecentFolder = null,
        bool longPathsEnabled = true, PreviewBitmapStore? sharedStore = null)
    {
        this.post = post;
        this.indexCache = indexCache;
        this.isRecentFolder = isRecentFolder;
        this.longPathsEnabled = longPathsEnabled;
        showHidden = showHiddenFiles;
        cache = new PreviewImageCache(renderScale, sharedStore);
        Preview = new ExplorerView { Cache = cache };
        if (indexCache is not null) indexCache.SnapshotsChanged += OnIndexSnapshotsChanged;
        Preview.SelectionChanged += (_, _) => StateChanged?.Invoke(this);
        Preview.ActivateRequested += (_, _) => ActivateSelection?.Invoke(this);
        Preview.ContextMenuRequested += (_, request) => ContextMenuRequested?.Invoke(this, request);
        Preview.PathsDropped += (_, request) => PathsDropped?.Invoke(this, request);
        Preview.DragRequested += (_, request) => DragRequested?.Invoke(this, request);
        Preview.CommandRequested += (_, command) => CommandRequested?.Invoke(this, command);
        Preview.SortRequested += async (_, column) =>
        {
            if (!closing) await SortAsync(column, column == sortColumn && !descending);
        };
        refreshTimer.Tick += async (_, _) =>
        {
            refreshTimer.Stop();
            if (!IsLoading && CurrentPath is not null) await ReloadAsync();
        };
    }

    public ExplorerView Preview { get; }
    public PreviewImageCache Cache => cache;
    public event Action<ExplorerTab>? StateChanged;
    /// <summary>Raised once when a navigation commits a different folder.</summary>
    public event Action<ExplorerTab, string>? LocationChanged;
    public event Action<ExplorerTab>? ActivateSelection;
    public event Action<ExplorerTab, ExplorerContextRequest>? ContextMenuRequested;
    public event Action<ExplorerTab, ExplorerDropRequest>? PathsDropped;
    public event Action<ExplorerTab, ExplorerDragRequest>? DragRequested;
    public event Action<ExplorerTab, ExplorerKeyCommand>? CommandRequested;
    public string? CurrentPath { get; private set; }
    public string? PendingPath { get; private set; }
    public string Filter { get; private set; } = "";
    public bool IsLoading { get; private set; }
    public string? Error { get; private set; }
    public bool IsDisposed { get; private set; }
    public int ItemCount => visibleEntries.Count;
    public int SelectedCount => Preview.SelectedCount;
    public bool CanGoBack => historyIndex > 0;
    public bool CanGoForward => historyIndex >= 0 && historyIndex < history.Count - 1;
    public bool IsTileView => tileView;
    public int SortColumn => sortColumn;
    public bool SortDescending => descending;
    /// <summary>True while a media column sorts read shell properties for the whole filtered list.</summary>
    public bool IsCollectingMetadata => collectingMetadata;
    public bool LongPathsEnabled { get => longPathsEnabled; set => longPathsEnabled = value; }

    public IReadOnlyList<FileEntry> SelectedEntries() =>
        Preview.SelectedPreviews.Select(preview => preview.Entry).ToArray();

    public Task NavigateAsync(string path)
    {
        PendingPath = null;
        return LoadAsync(path, NavigationKind.New, -1);
    }

    public Task ReloadAsync() => CurrentPath is null ? Task.CompletedTask : LoadAsync(CurrentPath, NavigationKind.Refresh, -1);
    public Task GoBackAsync() => CanGoBack ? LoadAsync(history[historyIndex - 1], NavigationKind.History, historyIndex - 1) : Task.CompletedTask;
    public Task GoForwardAsync() => CanGoForward ? LoadAsync(history[historyIndex + 1], NavigationKind.History, historyIndex + 1) : Task.CompletedTask;

    public static string DisplayName(string path)
    {
        try
        {
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            return string.IsNullOrEmpty(name) ? path : name;
        }
        catch (ArgumentException) { return path; }
    }

    /// <summary>A comparable path form that keeps a drive or share root's separator.</summary>
    internal static string NormalizePath(string path) => Path.TrimEndingDirectorySeparator(path);

    /// <summary>The parent folder of a path, or null at a drive or share root.</summary>
    internal static string? ParentPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return PathPolicy.Parent(PathPolicy.Normalize(path)); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        { return null; }
    }

    public void SetPendingPath(string path) => PendingPath = path;

    public async Task LoadPendingAsync()
    {
        if (PendingPath is not { } path) return;
        PendingPath = null;
        await NavigateAsync(path);
        if (CurrentPath is null && Error is not null) PendingPath = path;
    }

    public async Task SetFilterAsync(string filter)
    {
        Filter = filter;
        await ApplyViewAsync();
    }

    public async Task SetShowHiddenAsync(bool value)
    {
        showHidden = value;
        await ApplyViewAsync();
    }

    public async Task SortAsync(int column, bool descend)
    {
        sortColumn = column;
        descending = descend;
        await ApplyViewAsync();
    }

    public void SelectAll()
    {
        Preview.SelectAll();
        StateChanged?.Invoke(this);
    }

    /// <summary>Switches between details and tiles, requesting shell icons at the right size.</summary>
    public void SetTileView(bool enabled)
    {
        if (tileView == enabled) return;
        tileView = enabled;
        Preview.CaptureSelection();
        cache.UsesThumbnails = enabled;
        Preview.SetTileView(enabled);
        Preview.RefreshIcons();
        Preview.RestoreSelection();
        Preview.ApplySortIndicator(sortColumn, descending);
        StateChanged?.Invoke(this);
    }

    /// <summary>Asks mounted rows to load fresh icons, for example after showing hidden items.</summary>
    public void RefreshIcons() => Preview.RefreshIcons();

    /// <summary>Reapplies the recent-folder highlight to existing previews only.</summary>
    public void RefreshRecentHighlights()
    {
        if (isRecentFolder is null) return;
        foreach (EntryPreview preview in Preview.AllEntries)
            preview.IsRecentFolder = preview.Entry.IsDirectory && isRecentFolder(preview.Entry.FullPath);
    }

    public void FocusList() => Preview.FocusList();

    private async Task LoadAsync(string input, NavigationKind kind, int newHistoryIndex)
    {
        string path;
        try
        {
            path = PathPolicy.Normalize(input, CurrentPath ?? Environment.CurrentDirectory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            Error = exception.Message;
            StateChanged?.Invoke(this);
            return;
        }

        // Leaving a long folder for its real parent stays possible even at 260+
        // characters; arbitrary entry into another long path stays gated.
        bool isCurrentParent = CurrentPath is { } currentPath &&
            PathPolicy.Parent(currentPath) is { } currentParent &&
            string.Equals(currentParent, path, StringComparison.OrdinalIgnoreCase);
        if (!longPathsEnabled && !isCurrentParent && PathPolicy.IsLongPath(path))
        {
            Error = "260자 이상의 긴 경로는 설정 > 일반의 '긴 경로(260자 이상) 지원'을 켜야 열 수 있습니다.";
            StateChanged?.Invoke(this);
            return;
        }

        loadCancellation?.Cancel();
        loadCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        loadCancellation = cancellation;
        IsLoading = true;
        Error = null;
        StateChanged?.Invoke(this);

        try
        {
            List<FileEntry> entries = await listing.ListAsync(path, new DirectoryQuery { ShowHidden = true, SkipSort = true }, cancellation.Token);
            if (cancellation.IsCancellationRequested || closing) return;
            bool changedLocation = !string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase);
            allEntries = entries;
            CurrentPath = path;
            Preview.BackgroundPath = path;
            if (kind == NavigationKind.New && (historyIndex < 0 || !string.Equals(history[historyIndex], path, StringComparison.OrdinalIgnoreCase)))
            {
                if (historyIndex + 1 < history.Count) history.RemoveRange(historyIndex + 1, history.Count - historyIndex - 1);
                history.Add(path);
                historyIndex = history.Count - 1;
            }
            else if (kind == NavigationKind.History) historyIndex = newHistoryIndex;

            if (changedLocation) { cache.Reset(); Preview.ResetSelection(); StartWatcher(path); TouchIndex(path); }
            if (changedLocation && sortColumn is 4 or 5) { sortColumn = 0; descending = false; }
            if (changedLocation) LocationChanged?.Invoke(this, path);
            await ApplyViewAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            if (!cancellation.IsCancellationRequested && !closing) Error = exception.Message;
        }
        finally
        {
            if (ReferenceEquals(loadCancellation, cancellation) && !closing)
            {
                IsLoading = false;
                StateChanged?.Invoke(this);
            }
        }
    }

    private async Task ApplyViewAsync()
    {
        viewCancellation?.Cancel();
        viewCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        viewCancellation = cancellation;
        CancellationToken token = cancellation.Token;
        int version = ++viewVersion;
        // A newer view supersedes any media collection the previous one started.
        if (collectingMetadata)
        {
            collectingMetadata = false;
            StateChanged?.Invoke(this);
        }

        List<FileEntry> snapshot = allEntries;
        bool mediaSort = sortColumn is 4 or 5;
        var query = new DirectoryQuery
        {
            Filter = Filter.Trim(),
            ShowHidden = showHidden,
            SortBy = SortColumnOf(sortColumn),
            Descending = descending
        };
        try
        {
            List<FileEntry> filtered;
            if (query.Filter.Length == 0)
                filtered = await listing.FilterAsync(snapshot, query, token);
            else if (CurrentPath is { } currentPath && indexCache?.FindForUse(currentPath) is { } indexed &&
                indexed.IsIndexedFolder(currentPath))
            {
                // A completed index for this folder (or an ancestor) makes the
                // search recursive, but only below the folder the tab shows.
                filtered = await Task.Run(
                    () => indexed.Search(currentPath, query.Filter, query.ShowHidden, token),
                    token);
            }
            else
                filtered = await listing.FilterAsync(snapshot, query, token);

            // Capture folder totals once for this view; the comparer must not
            // consult the mutable cache during List.Sort.
            Dictionary<string, long>? folderSizes = null;
            if (indexCache is not null)
            {
                folderSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (FileEntry entry in filtered)
                {
                    if (!entry.IsDirectory) continue;
                    if (indexCache.GetFolderSize(entry.FullPath) is { } size)
                        folderSizes[entry.FullPath] = size;
                }
            }
            Func<string, long?>? folderSize = folderSizes is null
                ? null
                : path => folderSizes.TryGetValue(path, out long size) ? size : null;
            IReadOnlyDictionary<string, MediaSortKey>? mediaKeys = null;
            if (mediaSort && filtered.Count > 0)
            {
                UpdateCollectingMetadata(version, true);
                try
                {
                    mediaKeys = await cache.ReadSortKeysAsync(filtered, token);
                }
                finally { UpdateCollectingMetadata(version, false); }
            }
            if (folderSize is not null || mediaKeys is not null)
            {
                query = query with
                {
                    SortContext = new DirectorySortContext { FolderSize = folderSize, MediaKeys = mediaKeys }
                };
            }

            List<FileEntry> result = await listing.SortAsync(filtered, query, token);
            if (closing || version != viewVersion || cancellation.IsCancellationRequested) return;
            Preview.CaptureSelection();
            visibleEntries = result.Select(entry => new EntryPreview(entry, cache,
                entry.IsDirectory && folderSizes is not null &&
                folderSizes.TryGetValue(entry.FullPath, out long total) ? total : null)
            {
                IsRecentFolder = entry.IsDirectory && isRecentFolder?.Invoke(entry.FullPath) == true
            }).ToList();
            Preview.SetEntries(visibleEntries);
            Preview.RestoreSelection();
            Preview.ApplySortIndicator(sortColumn, descending);
            StateChanged?.Invoke(this);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private static DirectorySortColumn SortColumnOf(int column) => column switch
    {
        1 => DirectorySortColumn.Modified,
        2 => DirectorySortColumn.Extension,
        3 => DirectorySortColumn.Size,
        4 => DirectorySortColumn.Resolution,
        5 => DirectorySortColumn.Duration,
        _ => DirectorySortColumn.Name
    };

    private void UpdateCollectingMetadata(int version, bool value)
    {
        if (version != viewVersion || collectingMetadata == value) return;
        collectingMetadata = value;
        StateChanged?.Invoke(this);
    }

    /// <summary>Reapplies the current filter and sort after an index is published or dropped.</summary>
    private void OnIndexSnapshotsChanged() => post(() =>
    {
        if (closing || IsDisposed) return;
        _ = ApplyViewAsync();
    });

    /// <summary>Marks the covering index as recently used when the tab commits a location.</summary>
    private void TouchIndex(string path)
    {
        if (indexCache is not null) _ = indexCache.FindForUse(path);
    }

    private void StartWatcher(string path)
    {
        int version = ++watcherVersion;
        watcher?.Dispose();
        watcher = null;
        _ = Task.Run(() =>
        {
            try
            {
                var candidate = new FileSystemWatcher(path)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes
                };
                FileSystemEventHandler changed = (_, _) => QueueRefresh();
                RenamedEventHandler renamed = (_, _) => QueueRefresh();
                ErrorEventHandler error = (_, _) => QueueRefresh();
                candidate.Changed += changed;
                candidate.Created += changed;
                candidate.Deleted += changed;
                candidate.Renamed += renamed;
                candidate.Error += error;
                candidate.EnableRaisingEvents = true;
                post(() =>
                {
                    if (closing || version != watcherVersion) candidate.Dispose();
                    else watcher = candidate;
                });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { }
        });
    }

    private void QueueRefresh() => post(() =>
    {
        if (closing || IsDisposed) return;
        refreshTimer.Stop();
        refreshTimer.Start();
    });

    public void Dispose()
    {
        if (IsDisposed) return;
        closing = true;
        IsDisposed = true;
        watcherVersion++;
        watcher?.Dispose();
        refreshTimer.Stop();
        if (indexCache is not null) indexCache.SnapshotsChanged -= OnIndexSnapshotsChanged;
        cache.Dispose();
        loadCancellation?.Cancel();
        loadCancellation?.Dispose();
        viewCancellation?.Cancel();
        viewCancellation?.Dispose();
    }

    private enum NavigationKind { New, History, Refresh }
}
