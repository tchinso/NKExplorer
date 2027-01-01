using Avalonia.Threading;
using NKExplorer.Core;
using NKExplorer.Diagnostics;
using NKExplorer.FileOperations;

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
    private readonly MoveUndoHistory? moveUndoHistory;
    private bool longPathsEnabled;
    private CancellationTokenSource? loadCancellation;
    private CancellationTokenSource? viewCancellation;
    private FileSystemWatcher? watcher;
    private List<FileEntry> allEntries = [];
    private readonly Dictionary<string, DeletedEntry> deletedEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> previousNames = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<EntryPreview> visibleEntries = Array.Empty<EntryPreview>();
    private int historyIndex = -1;
    private int viewVersion;
    private int contentGeneration;
    private int sourceVersion;
    private int watcherVersion;
    private int locationVersion;
    private int deletionCacheVersion;
    private int refreshQueued;
    private int sortColumn;
    private bool descending;
    private bool showHidden;
    private bool tileView;
    private bool collectingMetadata;
    private bool closing;
    private Task? pendingLoadTask;

    // Sorted base for the current source/hidden/sort/index state, plus the most
    // recent name-filtered view so narrowing a search stays in sorted order.
    private List<FileEntry>? sortedBase;
    private int baseSourceVersion = -1;
    private bool baseHidden;
    private int baseSortColumn = -1;
    private bool baseDescending;
    private List<FileEntry>? previousFiltered;
    private List<FileEntry>? previousBase;
    private string previousFilter = string.Empty;

    public ExplorerTab(bool showHiddenFiles, Action<Action> post, double renderScale = 1,
        DirectoryIndexCache? indexCache = null, Func<string, bool>? isRecentFolder = null,
        bool longPathsEnabled = true, PreviewBitmapStore? sharedStore = null, MoveUndoHistory? moveUndoHistory = null)
    {
        this.post = post;
        this.indexCache = indexCache;
        this.isRecentFolder = isRecentFolder;
        this.moveUndoHistory = moveUndoHistory;
        this.longPathsEnabled = longPathsEnabled;
        showHidden = showHiddenFiles;
        cache = new PreviewImageCache(renderScale, sharedStore);
        Preview = new ExplorerView { Cache = cache };
        if (indexCache is not null)
        {
            indexCache.SnapshotsChanged += OnIndexSnapshotsChanged;
            indexCache.ExclusionsChanged += OnIndexExclusionsChanged;
        }
        if (moveUndoHistory is not null) moveUndoHistory.Changed += OnMoveUndoChanged;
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
    /// <summary>Number of preview objects materialized for the current view (diagnostics and tests).</summary>
    internal int MaterializedPreviewCount => visibleEntries is PreviewEntryList lazy ? lazy.CreatedCount : visibleEntries.Count;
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
    internal int LocationVersion => locationVersion;
    internal int DeletionCacheVersion => deletionCacheVersion;

    public IReadOnlyList<FileEntry> SelectedEntries() =>
        Preview.SelectedPreviews.Select(preview => preview.Entry).ToArray();

    /// <summary>Deleted placeholders are selectable for undo but are not filesystem items.</summary>
    public IReadOnlyList<FileEntry> SelectedLiveEntries() =>
        Preview.SelectedPreviews.Where(preview => !preview.IsDeleted).Select(preview => preview.Entry).ToArray();

    public bool CanUndoDeleteSelection => Preview.SelectedPreviews.Any(CanUndoDelete);
    public bool CanUndoRenameSelection => Preview.SelectedPreviews.Any(CanUndoRename);

    internal IReadOnlyList<(FileEntry Entry, RecycleFileOperations.Token Token)> SelectedDeletedEntries() =>
        Preview.SelectedPreviews.Where(CanUndoDelete)
            .Select(preview => deletedEntries[preview.FullPath])
            .Select(deleted => (deleted.Entry, deleted.Token!)).ToArray();

    internal IReadOnlyList<(FileEntry Entry, string PreviousPath)> SelectedRenamedEntries() =>
        Preview.SelectedPreviews.Where(CanUndoRename)
            .Select(preview => (preview.Entry, previousNames[preview.FullPath])).ToArray();

    private bool CanUndoDelete(EntryPreview preview) => preview.IsDeleted &&
        deletedEntries.TryGetValue(preview.FullPath, out DeletedEntry? deleted) && deleted.Token is { IsAvailable: true } &&
        !PathExists(preview.FullPath);

    private static bool CanUndoRename(EntryPreview preview) => preview.CanUndoRename;

    private bool CanUndoRenamePath(string path) => previousNames.TryGetValue(path, out string? previousPath) &&
        PathExists(path) &&
        (string.Equals(path, previousPath, StringComparison.OrdinalIgnoreCase) || !PathExists(previousPath));

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    internal void RememberRename(string oldPath, string newPath)
    {
        previousNames[newPath] = oldPath;
        RefreshRenameUndoAvailability(newPath);
    }

    internal void ForgetRename(string currentPath)
    {
        previousNames.Remove(currentPath);
        RefreshRenameUndoAvailability(currentPath);
    }

    private void RefreshRenameUndoAvailability(string path)
    {
        IEnumerable<EntryPreview> materialized = visibleEntries is PreviewEntryList lazy
            ? lazy.CreatedPreviews : visibleEntries;
        foreach (EntryPreview preview in materialized)
            if (string.Equals(preview.FullPath, path, StringComparison.OrdinalIgnoreCase))
                preview.RefreshRenameUndoAvailability();
    }

    private void OnMoveUndoChanged(string path)
    {
        IEnumerable<EntryPreview> materialized = visibleEntries is PreviewEntryList lazy
            ? lazy.CreatedPreviews : visibleEntries;
        foreach (EntryPreview preview in materialized)
            if (string.Equals(preview.FullPath, path, StringComparison.OrdinalIgnoreCase))
                preview.RefreshMoveUndoAvailability();
    }

    internal async Task RememberDeletedAsync(FileEntry entry, RecycleFileOperations.Token? token)
    {
        if (File.Exists(entry.FullPath) || Directory.Exists(entry.FullPath)) return;
        indexCache?.ExcludeIndexPath(entry.FullPath, entry.IsDirectory);
        deletedEntries[entry.FullPath] = new DeletedEntry(entry, token);
        if (string.Equals(Path.GetDirectoryName(entry.FullPath), CurrentPath, StringComparison.OrdinalIgnoreCase) &&
            !allEntries.Any(item => string.Equals(item.FullPath, entry.FullPath, StringComparison.OrdinalIgnoreCase)))
            allEntries = [.. allEntries, entry];
        InvalidateSource();
        await ApplyViewAsync();
    }

    internal async Task ForgetDeletedAsync(string path)
    {
        deletedEntries.Remove(path);
        indexCache?.UnexcludeIndexPath(path, Directory.Exists(path));
        await ReloadAsync();
    }

    /// <summary>Explicit user refresh clears the temporary deletion placeholders.</summary>
    internal Task RefreshAsync()
    {
        deletionCacheVersion++;
        deletedEntries.Clear();
        return ReloadAsync();
    }

    private void InvalidateSource()
    {
        sourceVersion++;
        sortedBase = null;
        previousFiltered = null;
        previousBase = null;
        previousFilter = string.Empty;
    }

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

    /// <summary>Loads a pending path once; concurrent callers share the identical in-flight task.</summary>
    public Task LoadPendingAsync()
    {
        if (pendingLoadTask is { } running) return running;
        if (PendingPath is not { } path) return Task.CompletedTask;
        PendingPath = null;
        return pendingLoadTask = LoadPendingCoreAsync(path);
    }

    private async Task LoadPendingCoreAsync(string path)
    {
        try
        {
            await NavigateAsync(path);
            if (CurrentPath is null && Error is not null) PendingPath = path;
        }
        finally
        {
            pendingLoadTask = null;
        }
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

    /// <summary>Updates the tile layout and requests appropriately sized thumbnails.</summary>
    internal void SetTileSize(int size, int spacing)
    {
        size = Math.Clamp(size, 76, 244);
        spacing = Math.Clamp(spacing, 0, 24);
        bool changed = cache.SetTileImageSize(size - 12);
        Preview.SetTileCellWidth(size + 2.0 * spacing);
        if (changed && tileView) Preview.RefreshIcons();
    }

    /// <summary>Asks mounted rows to load fresh icons, for example after showing hidden items.</summary>
    public void RefreshIcons() => Preview.RefreshIcons();

    /// <summary>Reapplies the recent-folder highlight to already materialized previews only.</summary>
    public void RefreshRecentHighlights()
    {
        if (isRecentFolder is null) return;
        if (visibleEntries is PreviewEntryList lazy)
        {
            foreach (EntryPreview preview in lazy.CreatedPreviews)
                preview.IsRecentFolder = preview.Entry.IsDirectory && isRecentFolder(preview.Entry.FullPath);
            return;
        }
        foreach (EntryPreview preview in visibleEntries)
            preview.IsRecentFolder = preview.Entry.IsDirectory && isRecentFolder(preview.Entry.FullPath);
    }

    public void FocusList() => Preview.FocusList();

    private async Task LoadAsync(string input, NavigationKind kind, int newHistoryIndex)
    {
        DebugLog.Event("navigation", $"Requested path={input}, current={CurrentPath}, kind={kind}, longPaths={longPathsEnabled}");
        string path;
        try
        {
            path = PathPolicy.Normalize(input, CurrentPath ?? Environment.CurrentDirectory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            DebugLog.Exception("navigation", $"Invalid path={input}.", exception);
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
            DebugLog.Event("navigation", $"Rejected long path={path}: {Error}");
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
            DebugLog.Event("navigation", $"Listed path={path}, entries={entries.Count}");
            bool changedLocation = !string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase);
            if (changedLocation)
            {
                locationVersion++;
                deletionCacheVersion++;
                deletedEntries.Clear();
            }
            else
            {
                // A new item at the same path must stay live, not become a stale placeholder.
                foreach ((string deletedPath, DeletedEntry deleted) in deletedEntries.ToArray())
                {
                    if (File.Exists(deletedPath) || Directory.Exists(deletedPath))
                    {
                        deletedEntries.Remove(deletedPath);
                        continue;
                    }
                    if (string.Equals(Path.GetDirectoryName(deletedPath), path, StringComparison.OrdinalIgnoreCase) &&
                        !entries.Any(item => string.Equals(item.FullPath, deletedPath, StringComparison.OrdinalIgnoreCase)))
                        entries.Add(deleted.Entry);
                }
            }
            allEntries = entries;
            InvalidateSource();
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
            DebugLog.Exception("navigation", $"Could not load path={path}.", exception);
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
        if (collectingMetadata)
        {
            collectingMetadata = false;
            StateChanged?.Invoke(this);
        }

        List<FileEntry> source = allEntries;
        string? currentPath = CurrentPath;
        string filter = Filter.Trim();
        if (filter.Length > 0 && currentPath is not null && indexCache is not null)
            _ = indexCache.FindForUse(currentPath);
        bool hidden = showHidden;
        int column = sortColumn;
        bool sortDescending = descending;
        try
        {
            DirectoryIndexCache.FolderSizeLookup lookup = indexCache is not null && currentPath is not null
                ? indexCache.CaptureFolderSizeLookup(currentPath) : DirectoryIndexCache.FolderSizeLookup.Empty;
            DirectoryIndexSnapshot? indexSnapshot = lookup.Current;
            bool recursiveSearch = filter.Length > 0 && currentPath is not null && indexSnapshot is not null &&
                indexSnapshot.IsIndexedFolder(currentPath);
            List<FileEntry> result;
            List<FileEntry>? resultBase = null;
            string? resultPreviousFilter = null;
            bool partialMediaSearch = false;

            if (recursiveSearch)
            {
                IReadOnlyList<IndexExclusion> exclusions = lookup.CurrentExclusions;
                List<FileEntry> matches = await Task.Run(() =>
                    SearchIndex(indexSnapshot!, currentPath!, filter, hidden, exclusions, token), token);
                if (IsStale(version, source, currentPath, token)) return;
                foreach (DeletedEntry deleted in deletedEntries.Values)
                {
                    FileEntry entry = deleted.Entry;
                    if (entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                        (hidden || (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0 && !entry.Name.StartsWith('.')) &&
                        !matches.Any(item => string.Equals(item.FullPath, entry.FullPath, StringComparison.OrdinalIgnoreCase)))
                        matches.Add(entry);
                }
                result = await SortSearchResultsAsync(matches, column, sortDescending, lookup, version, token);
                if (IsStale(version, source, currentPath, token)) return;
            }
            else
            {
                List<FileEntry>? baseList = IsBaseValid(source, hidden, column, sortDescending) ? sortedBase : null;
                if (baseList is null && (column is 4 or 5) && filter.Length > 0)
                {
                    // With no full media snapshot yet, collect shell metadata only
                    // for the matching entries; the partial result is never cached
                    // as the full-folder sorted base.
                    List<FileEntry> matches = await listing.FilterAsync(source,
                        new DirectoryQuery { Filter = filter, ShowHidden = hidden }, token);
                    if (IsStale(version, source, currentPath, token)) return;
                    result = await SortSearchResultsAsync(matches, column, sortDescending, lookup, version, token);
                    if (IsStale(version, source, currentPath, token)) return;
                    partialMediaSearch = true;
                }
                else
                {
                    if (baseList is null)
                    {
                        baseList = await BuildSortedBaseAsync(source, hidden, column, sortDescending, lookup, version, token);
                        if (baseList is null || IsStale(version, source, currentPath, token)) return;
                        sortedBase = baseList;
                        baseSourceVersion = sourceVersion;
                        baseHidden = hidden;
                        baseSortColumn = column;
                        baseDescending = sortDescending;
                        previousFiltered = null;
                        previousBase = null;
                        previousFilter = string.Empty;
                    }
                    if (filter.Length == 0)
                    {
                        result = baseList;
                        resultPreviousFilter = string.Empty;
                    }
                    else if (previousFiltered is not null && ReferenceEquals(previousBase, baseList) &&
                        filter.Length >= previousFilter.Length && filter.Contains(previousFilter, StringComparison.OrdinalIgnoreCase))
                    {
                        // The new query only narrows the previous one; the base order is already sorted.
                        result = await listing.FilterAsync(previousFiltered,
                            new DirectoryQuery { Filter = filter, ShowHidden = true }, token);
                        resultBase = baseList;
                        resultPreviousFilter = filter;
                    }
                    else
                    {
                        result = await listing.FilterAsync(baseList,
                            new DirectoryQuery { Filter = filter, ShowHidden = true }, token);
                        resultBase = baseList;
                        resultPreviousFilter = filter;
                    }
                    if (IsStale(version, source, currentPath, token)) return;
                }
            }

            Preview.CaptureSelection();
            contentGeneration++;
            int generation = contentGeneration;
            Func<string, long?>? folderSize = lookup.HasSnapshots ? lookup.GetTotalSize : null;
            visibleEntries = new PreviewEntryList(result, cache, folderSize, isRecentFolder, generation,
                path => deletedEntries.ContainsKey(path), CanUndoRenamePath,
                moveUndoHistory is null ? null : moveUndoHistory.CanUndo);
            Preview.SetEntries(visibleEntries);
            Preview.RestoreSelection();
            Preview.ApplySortIndicator(column, sortDescending);
            if (!recursiveSearch && !partialMediaSearch)
            {
                previousFiltered = result;
                previousBase = resultBase;
                previousFilter = resultPreviousFilter ?? string.Empty;
            }
            else
            {
                previousFiltered = null;
                previousBase = null;
                previousFilter = string.Empty;
            }
            StateChanged?.Invoke(this);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private bool IsStale(int version, List<FileEntry> source, string? currentPath, CancellationToken token) =>
        closing || version != viewVersion || token.IsCancellationRequested || !ReferenceEquals(allEntries, source) ||
        !string.Equals(CurrentPath, currentPath, StringComparison.OrdinalIgnoreCase);

    private bool IsBaseValid(List<FileEntry> source, bool hidden, int column, bool descending) =>
        sortedBase is not null && baseSourceVersion == sourceVersion && baseHidden == hidden &&
        baseSortColumn == column && baseDescending == descending;

    private async Task<List<FileEntry>?> BuildSortedBaseAsync(List<FileEntry> source, bool hidden, int column,
        bool descending, DirectoryIndexCache.FolderSizeLookup lookup, int version, CancellationToken token)
    {
        DirectorySortColumn sortBy = SortColumnOf(column);
        DirectorySortContext? context = null;
        List<FileEntry>? mediaSource = null;
        if (column == 4 || column == 5)
        {
            mediaSource = await listing.FilterAsync(source, new DirectoryQuery { Filter = "", ShowHidden = hidden }, token);
            if (closing || version != viewVersion || token.IsCancellationRequested) return null;
            UpdateCollectingMetadata(version, true);
            IReadOnlyDictionary<string, MediaSortKey> mediaKeys;
            try
            {
                mediaKeys = await cache.ReadSortKeysAsync(mediaSource, token);
            }
            finally { UpdateCollectingMetadata(version, false); }
            if (closing || version != viewVersion || token.IsCancellationRequested) return null;
            context = new DirectorySortContext { MediaKeys = mediaKeys };
        }
        else if (column == 3 && lookup.HasSnapshots)
        {
            context = new DirectorySortContext { FolderSize = lookup.GetTotalSize };
        }

        if (mediaSource is not null)
        {
            var sortQuery = new DirectoryQuery
            {
                ShowHidden = hidden, SortBy = sortBy, Descending = descending, SortContext = context
            };
            return await listing.SortAsync(mediaSource, sortQuery, token);
        }
        return await listing.FilterAndSortAsync(source, new DirectoryQuery
        {
            Filter = string.Empty, ShowHidden = hidden, SortBy = sortBy, Descending = descending, SortContext = context
        }, token);
    }

    private async Task<List<FileEntry>> SortSearchResultsAsync(List<FileEntry> matches, int column, bool descending,
        DirectoryIndexCache.FolderSizeLookup lookup, int version, CancellationToken token)
    {
        if (matches.Count == 0) return matches;
        DirectorySortColumn sortBy = SortColumnOf(column);
        DirectorySortContext? context = null;
        if (column is 4 or 5)
        {
            UpdateCollectingMetadata(version, true);
            IReadOnlyDictionary<string, MediaSortKey> mediaKeys;
            try { mediaKeys = await cache.ReadSortKeysAsync(matches, token); }
            finally { UpdateCollectingMetadata(version, false); }
            context = new DirectorySortContext { MediaKeys = mediaKeys };
        }
        else if (column == 3 && lookup.HasSnapshots)
        {
            context = new DirectorySortContext { FolderSize = lookup.GetTotalSize };
        }
        return await listing.SortAsync(matches, new DirectoryQuery
        {
            ShowHidden = true, SortBy = sortBy, Descending = descending, SortContext = context
        }, token);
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
        sortedBase = null;
        previousFiltered = null;
        previousBase = null;
        previousFilter = string.Empty;
        _ = ApplyViewAsync();
    });

    /// <summary>A changed exclusion set only re-filters views currently searching through an index.</summary>
    private void OnIndexExclusionsChanged() => post(() =>
    {
        if (closing || IsDisposed || CurrentPath is null) return;
        if (Filter.Trim().Length == 0) return;
        if (indexCache?.FindFor(CurrentPath) is not { } snapshot || !snapshot.IsIndexedFolder(CurrentPath)) return;
        _ = ApplyViewAsync();
    });

    private static List<FileEntry> SearchIndex(DirectoryIndexSnapshot snapshot, string scope, string filter,
        bool showHidden, IReadOnlyList<IndexExclusion> exclusions, CancellationToken token)
    {
        List<FileEntry> matches = snapshot.Search(scope, filter, showHidden, token);
        if (exclusions.Count == 0) return matches;
        var filtered = new List<FileEntry>(matches.Count);
        int examined = 0;
        foreach (FileEntry entry in matches)
        {
            if ((++examined & 255) == 0) token.ThrowIfCancellationRequested();
            if (!DirectoryIndexCache.IsExcluded(entry.FullPath, exclusions)) filtered.Add(entry);
        }
        return filtered;
    }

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
                ErrorEventHandler error = (_, args) =>
                {
                    DebugLog.Exception("watcher", $"Folder watcher failed path={path}.", args.GetException());
                    QueueRefresh();
                };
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
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            { DebugLog.Exception("watcher", $"Could not watch path={path}.", exception); }
        });
    }

    /// <summary>Coalesces bursts of watcher events into one UI post and one trailing refresh timer.</summary>
    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
        post(() =>
        {
            Volatile.Write(ref refreshQueued, 0);
            if (closing || IsDisposed) return;
            refreshTimer.Stop();
            refreshTimer.Start();
        });
    }

    public void Dispose()
    {
        if (IsDisposed) return;
        closing = true;
        IsDisposed = true;
        watcherVersion++;
        watcher?.Dispose();
        refreshTimer.Stop();
        if (indexCache is not null)
        {
            indexCache.SnapshotsChanged -= OnIndexSnapshotsChanged;
            indexCache.ExclusionsChanged -= OnIndexExclusionsChanged;
        }
        if (moveUndoHistory is not null) moveUndoHistory.Changed -= OnMoveUndoChanged;
        cache.Dispose();
        loadCancellation?.Cancel();
        loadCancellation?.Dispose();
        viewCancellation?.Cancel();
        viewCancellation?.Dispose();
    }

    private sealed record DeletedEntry(FileEntry Entry, RecycleFileOperations.Token? Token);
    private enum NavigationKind { New, History, Refresh }
}
