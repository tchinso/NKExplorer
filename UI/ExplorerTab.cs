using NKExplorer.Core;
using NKExplorer.Media;
using System.Collections.Specialized;
using System.Runtime.InteropServices;

namespace NKExplorer.UI;

/// <summary>Owns one folder, its navigation history and its virtualized list.</summary>
internal sealed class ExplorerTab : TabPage
{
    private readonly DirectoryListingService listing = new();
    private readonly ListView list = new();
    private readonly List<string> history = [];
    private readonly System.Windows.Forms.Timer refreshTimer = new() { Interval = 450 };
    private readonly System.Windows.Forms.Timer previewTimer = new() { Interval = 80 };
    private readonly MediaPreviewCache previews;
    private readonly SynchronizationContext uiContext;
    private CancellationTokenSource? loadCancellation;
    private CancellationTokenSource? viewCancellation;
    private FileSystemWatcher? watcher;
    private List<FileEntry> allEntries = [];
    private List<FileEntry> visibleEntries = [];
    private int historyIndex = -1;
    private int viewVersion;
    private int watcherVersion;
    private int sortColumn;
    private bool descending;
    private bool showHidden;
    private bool tileView;
    private bool updatingSelection;
    private bool closing;

    public ExplorerTab(bool showHiddenFiles)
    {
        uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        showHidden = showHiddenFiles;
        previews = new MediaPreviewCache(() =>
        {
            if (!closing && !previewTimer.Enabled) previewTimer.Start();
        });
        previewTimer.Tick += (_, _) => { previewTimer.Stop(); list.Invalidate(); };
        Text = "새 탭";
        Padding = Padding.Empty;
        list.Dock = DockStyle.Fill;
        list.View = View.Details;
        list.VirtualMode = true;
        list.FullRowSelect = true;
        list.SmallImageList = previews.SmallImages;
        list.LargeImageList = previews.LargeImages;
        list.HideSelection = false;
        list.MultiSelect = true;
        list.LabelWrap = false;
        list.AllowDrop = true;
        list.ShowItemToolTips = true;
        list.Columns.Add("이름", 260);
        list.Columns.Add("수정한 날짜", 145);
        list.Columns.Add("유형", 100);
        list.Columns.Add("크기", 90, HorizontalAlignment.Right);
        list.Columns.Add("해상도", 105);
        list.Columns.Add("재생 시간", 90);
        list.RetrieveVirtualItem += RetrieveItem;
        list.ColumnClick += async (_, e) =>
        {
            if (e.Column > 3) return;
            if (sortColumn == e.Column) descending = !descending;
            else { sortColumn = e.Column; descending = false; }
            await ApplyViewAsync();
        };
        list.ItemActivate += (_, _) => ActivateSelection?.Invoke(this);
        list.ItemDrag += (_, _) =>
        {
            string[] paths = SelectedEntries().Select(entry => entry.FullPath).ToArray();
            if (paths.Length == 0) return;
            var files = new StringCollection();
            files.AddRange(paths);
            var data = new DataObject();
            data.SetFileDropList(files);
            list.DoDragDrop(data, DragDropEffects.Copy | DragDropEffects.Move);
        };
        list.DragEnter += SetDropEffect;
        list.DragOver += SetDropEffect;
        list.DragDrop += (_, e) =>
        {
            if (e.Effect == DragDropEffects.None || e.Data?.GetData(DataFormats.FileDrop) is not string[] paths) return;
            string? target = DropTarget(list.PointToClient(new Point(e.X, e.Y)));
            if (target is not null) PathsDropped?.Invoke(this, paths, target, e.Effect == DragDropEffects.Move);
        };
        list.SelectedIndexChanged += (_, _) => { if (!updatingSelection) StateChanged?.Invoke(this); };
        list.MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            ListViewItem? item = list.GetItemAt(e.X, e.Y);
            if (item is not null && !item.Selected)
            {
                SetSelection(-1, false);
                SetSelection(item.Index, true);
            }
            ContextMenuRequested?.Invoke(this, list.PointToScreen(e.Location), item is null);
        };
        list.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Apps || (e.Shift && e.KeyCode == Keys.F10))
            {
                Point point = list.PointToScreen(new Point(30, 30));
                ContextMenuRequested?.Invoke(this, point, list.SelectedIndices.Count == 0);
                e.Handled = true;
            }
        };
        Controls.Add(list);
        refreshTimer.Tick += async (_, _) =>
        {
            refreshTimer.Stop();
            if (!IsLoading && CurrentPath is not null) await ReloadAsync();
        };
    }

    public event Action<ExplorerTab>? StateChanged;
    public event Action<ExplorerTab>? ActivateSelection;
    public event Action<ExplorerTab, Point, bool>? ContextMenuRequested;
    public event Action<ExplorerTab, string[], string, bool>? PathsDropped;
    public string? CurrentPath { get; private set; }
    public string? PendingPath { get; private set; }
    public string Filter { get; private set; } = "";
    public bool IsLoading { get; private set; }
    public string? Error { get; private set; }
    public int ItemCount => visibleEntries.Count;
    public int SelectedCount => list.SelectedIndices.Count;
    public bool CanGoBack => historyIndex > 0;
    public bool CanGoForward => historyIndex >= 0 && historyIndex < history.Count - 1;

    public IReadOnlyList<FileEntry> SelectedEntries()
    {
        var selected = new List<FileEntry>(list.SelectedIndices.Count);
        foreach (int index in list.SelectedIndices)
            if ((uint)index < (uint)visibleEntries.Count) selected.Add(visibleEntries[index]);
        return selected;
    }

    public Task NavigateAsync(string path)
    {
        PendingPath = null;
        return LoadAsync(path, NavigationKind.New, -1);
    }
    public Task ReloadAsync() => CurrentPath is null ? Task.CompletedTask : LoadAsync(CurrentPath, NavigationKind.Refresh, -1);
    public Task GoBackAsync() => CanGoBack ? LoadAsync(history[historyIndex - 1], NavigationKind.History, historyIndex - 1) : Task.CompletedTask;
    public Task GoForwardAsync() => CanGoForward ? LoadAsync(history[historyIndex + 1], NavigationKind.History, historyIndex + 1) : Task.CompletedTask;

    public void SetPendingPath(string path)
    {
        PendingPath = path;
        try { Text = DisplayName(path); }
        catch (ArgumentException) { Text = path; }
        ToolTipText = path;
    }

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

    public void SelectAll()
    {
        SetSelection(-1, true);
        StateChanged?.Invoke(this);
    }

    private void SetSelection(int index, bool selected)
    {
        var state = new NativeListItemState { State = selected ? 2u : 0u, StateMask = 2 };
        SendMessage(list.Handle, 0x102B, (IntPtr)index, ref state); // LVM_SETITEMSTATE, LVIS_SELECTED
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeListItemState
    {
        public uint Mask;
        public int Item;
        public int SubItem;
        public uint State;
        public uint StateMask;
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr itemIndex, ref NativeListItemState item);

    public void FocusList() => list.Focus();

    public void SetTileView(bool enabled)
    {
        tileView = enabled;
        list.LabelWrap = enabled;
        list.View = enabled ? View.LargeIcon : View.Details;
        list.Invalidate();
    }

    private string? DropTarget(Point point)
    {
        int index = list.GetItemAt(point.X, point.Y)?.Index ?? -1;
        return (uint)index < (uint)visibleEntries.Count && visibleEntries[index].IsDirectory
            ? visibleEntries[index].FullPath : CurrentPath;
    }

    private void SetDropEffect(object? sender, DragEventArgs e)
    {
        e.Effect = DragDropEffects.None;
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) != true ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
        string? target = DropTarget(list.PointToClient(new Point(e.X, e.Y)));
        if (target is null) return;
        bool move = (e.KeyState & 4) != 0 || ((e.KeyState & 8) == 0 &&
            paths.All(path => string.Equals(Path.GetPathRoot(path), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase)));
        DragDropEffects desired = move ? DragDropEffects.Move : DragDropEffects.Copy;
        e.Effect = (e.AllowedEffect & desired) != 0 ? desired :
            (e.AllowedEffect & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy :
            (e.AllowedEffect & DragDropEffects.Move) != 0 ? DragDropEffects.Move : DragDropEffects.None;
    }

    private async Task LoadAsync(string input, NavigationKind kind, int newHistoryIndex)
    {
        string path;
        try
        {
            string expanded = Environment.ExpandEnvironmentVariables(input.Trim().Trim('"'));
            path = Path.GetFullPath(expanded, CurrentPath ?? Environment.CurrentDirectory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            Error = exception.Message;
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
            if (kind == NavigationKind.New && (historyIndex < 0 || !string.Equals(history[historyIndex], path, StringComparison.OrdinalIgnoreCase)))
            {
                if (historyIndex + 1 < history.Count) history.RemoveRange(historyIndex + 1, history.Count - historyIndex - 1);
                history.Add(path);
                historyIndex = history.Count - 1;
            }
            else if (kind == NavigationKind.History) historyIndex = newHistoryIndex;

            Text = DisplayName(path);
            ToolTipText = path;
            if (changedLocation) { previews.Reset(); StartWatcher(path); }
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
        int version = ++viewVersion;
        List<FileEntry> snapshot = allEntries;
        var query = new DirectoryQuery
        {
            Filter = Filter.Trim(),
            ShowHidden = showHidden,
            SortBy = sortColumn switch
            {
                1 => DirectorySortColumn.Modified,
                2 => DirectorySortColumn.Extension,
                3 => DirectorySortColumn.Size,
                _ => DirectorySortColumn.Name
            },
            Descending = descending
        };
        try
        {
            List<FileEntry> result = await listing.FilterAndSortAsync(snapshot, query, cancellation.Token);
            if (closing || version != viewVersion || cancellation.IsCancellationRequested) return;
            HashSet<string>? selectedPaths = list.SelectedIndices.Count is > 0 and <= 4096
                ? SelectedEntries().Select(entry => entry.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;
            list.BeginUpdate();
            updatingSelection = true;
            try
            {
                list.VirtualListSize = 0;
                visibleEntries = result;
                list.VirtualListSize = result.Count;
                if (selectedPaths is not null)
                {
                    for (int index = 0; index < result.Count && selectedPaths.Count > 0; index++)
                        if (selectedPaths.Remove(result[index].FullPath)) SetSelection(index, true);
                }
                list.Invalidate();
            }
            finally { updatingSelection = false; list.EndUpdate(); }
            StateChanged?.Invoke(this);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private void RetrieveItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if ((uint)e.ItemIndex >= (uint)visibleEntries.Count) { e.Item = new ListViewItem(); return; }
        FileEntry entry = visibleEntries[e.ItemIndex];
        string type = entry.IsDirectory ? "파일 폴더" : string.IsNullOrEmpty(entry.Extension) ? "파일" : $"{entry.Extension} 파일";
        string size = entry.IsDirectory ? "" : FormatSize(entry.Length);
        MediaMetadata? info = previews.Metadata(entry);
        string resolution = info is { Width: > 0, Height: > 0 } ? $"{info.Width} × {info.Height}" : "";
        string duration = info?.Duration is { } length ? FormatDuration(length) : "";
        string detail = string.Join(" · ", new[] { resolution, duration }.Where(value => value.Length > 0));
        string label = tileView && detail.Length > 0 ? $"{entry.Name}\n{detail}" : entry.Name;
        e.Item = new ListViewItem([label, entry.LastWriteTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), type, size, resolution, duration])
        {
            ImageKey = previews.ImageKey(entry),
            ToolTipText = detail.Length > 0 ? $"{entry.Name}\n{detail}" : entry.Name
        };
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) return "";
        long hours = (long)duration.TotalHours;
        return hours > 0 ? $"{hours:00}:{duration.Minutes:00}:{duration.Seconds:00}" : $"{duration.Minutes:00}:{duration.Seconds:00}";
    }

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes:N0} {units[unit]}" : $"{value:N1} {units[unit]}";
    }

    private static string DisplayName(string path)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        return string.IsNullOrEmpty(name) ? path : name;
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
                uiContext.Post(_ =>
                {
                    if (closing || version != watcherVersion) candidate.Dispose();
                    else watcher = candidate;
                }, null);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { }
        });
    }

    private void QueueRefresh() => uiContext.Post(_ =>
    {
        if (closing || IsDisposed) return;
        refreshTimer.Stop();
        refreshTimer.Start();
    }, null);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            closing = true;
            watcherVersion++;
            watcher?.Dispose();
            refreshTimer.Dispose();
            previewTimer.Dispose();
            list.SmallImageList = null;
            list.LargeImageList = null;
            previews.Dispose();
            loadCancellation?.Cancel();
            loadCancellation?.Dispose();
            viewCancellation?.Cancel();
            viewCancellation?.Dispose();
        }
        base.Dispose(disposing);
    }

    private enum NavigationKind { New, History, Refresh }
}
