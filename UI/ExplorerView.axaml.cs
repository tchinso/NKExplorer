using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace NKExplorer.UI;

/// <summary>
/// Virtualized details and tile presentation of one folder. Details mode uses the
/// list's own extended selection; tiles keep a file-level selection so rows of
/// tiles can stay virtualized.
/// </summary>
public sealed partial class ExplorerView : UserControl
{
    private const double TileCellWidth = 140;
    private readonly List<EntryPreview> entries = [];
    private readonly HashSet<EntryPreview> tileSelection = [];
    private readonly HashSet<string> selectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private DataTemplate? detailsTemplate;
    private DataTemplate? tileRowTemplate;
    private EntryPreview? anchor;
    private EntryPreview? pressedPreview;
    private PointerPressedEventArgs? dragStart;
    private Point dragOrigin;
    private bool tileView;
    private bool syncingSelection;
    private int lastRowCount = -1;

    public ExplorerView()
    {
        InitializeComponent();
        detailsTemplate = (DataTemplate?)Resources["DetailsRow"];
        tileRowTemplate = (DataTemplate?)Resources["TileRow"];
        List.ItemTemplate = detailsTemplate;
        List.SelectionChanged += OnSelectionChanged;
        List.AddHandler(PointerPressedEvent, OnPointerPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        List.AddHandler(PointerMovedEvent, OnPointerMoved, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        List.AddHandler(PointerReleasedEvent, OnPointerReleased, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // Rows and tiles handle the pointer themselves, so the gesture must be
        // observed even when a container reports the event as handled.
        List.AddHandler(DoubleTappedEvent, OnDoubleTapped,
            Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        List.KeyDown += OnListKeyDown;
        List.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        List.AddHandler(DragDrop.DropEvent, OnDrop);
        DragDrop.SetAllowDrop(List, true);
        List.SizeChanged += (_, _) => RebuildTileRows();
    }

    /// <summary>Raised when the set of selected rows changes.</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>Raised when the user opens the selection, by double click or Enter.</summary>
    public event EventHandler? ActivateRequested;

    /// <summary>Raised with the screen position of a shell context menu request.</summary>
    public event EventHandler<ExplorerContextRequest>? ContextMenuRequested;

    /// <summary>Raised when files are dropped on a folder row or on the background.</summary>
    public event EventHandler<ExplorerDropRequest>? PathsDropped;

    /// <summary>Raised when a sortable column header is clicked.</summary>
    public event EventHandler<int>? SortRequested;

    /// <summary>Raised for list shortcuts that the window owns.</summary>
    public event EventHandler<ExplorerKeyCommand>? CommandRequested;

    public ListBox Items => List;

    /// <summary>The image cache all previews of this view resolve through.</summary>
    internal PreviewImageCache? Cache { get; set; }

    internal IReadOnlyList<EntryPreview> AllEntries => entries;

    internal IReadOnlyList<EntryPreview> SelectedPreviews
    {
        get
        {
            if (!tileView)
                return List.SelectedItems is { } items
                    ? items.OfType<EntryPreview>().ToArray()
                    : [];
            return tileSelection.ToArray();
        }
    }

    public int SelectedCount => SelectedPreviews.Count;

    internal void SetEntries(IReadOnlyList<EntryPreview> value)
    {
        syncingSelection = true;
        try
        {
            entries.Clear();
            entries.AddRange(value);
            anchor = null;
            pressedPreview = null;
            // Previews of the previous folder must not keep selection flags or
            // stay aliased by the rows that are about to be replaced.
            ClearTileSelection();
            if (!tileView)
            {
                List.ItemsSource = value;
                List.SelectedItems?.Clear();
            }
        }
        finally { syncingSelection = false; }

        // Another folder often has the same column and row counts, so a cached
        // tile layout would otherwise keep showing the previous folder's entries.
        if (tileView) RebuildTileRows(force: true);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void SetTileView(bool enabled)
    {
        if (tileView == enabled) return;
        tileView = enabled;
        HeaderHost.IsVisible = !enabled;
        List.Classes.Set("tiles", enabled);
        anchor = null;
        syncingSelection = true;
        try
        {
            List.SelectedItems?.Clear();
            if (enabled)
            {
                ClearTileSelection();
                List.ItemTemplate = tileRowTemplate;
                RebuildTileRows(force: true);
            }
            else
            {
                List.ItemTemplate = detailsTemplate;
                List.ItemsSource = entries;
                ApplyPathSelection();
            }
        }
        finally { syncingSelection = false; }
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void SelectAll()
    {
        if (!tileView)
        {
            syncingSelection = true;
            try
            {
                List.SelectedItems?.Clear();
                if (List.ItemsSource is not null)
                    foreach (EntryPreview preview in entries) List.SelectedItems!.Add(preview);
            }
            finally { syncingSelection = false; }
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        ClearTileSelection();
        foreach (EntryPreview preview in entries)
        {
            preview.IsSelected = true;
            tileSelection.Add(preview);
        }
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void FocusList() => List.Focus();

    internal void ClearSelection()
    {
        if (!tileView)
        {
            syncingSelection = true;
            try { List.SelectedItems?.Clear(); }
            finally { syncingSelection = false; }
        }
        else ClearTileSelection();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Drops the remembered selection, for a newly opened folder.</summary>
    internal void ResetSelection()
    {
        selectedPaths.Clear();
        anchor = null;
        if (!tileView)
        {
            syncingSelection = true;
            try { List.SelectedItems?.Clear(); }
            finally { syncingSelection = false; }
        }
        else ClearTileSelection();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Clears loaded icons and asks the currently displayed rows for fresh ones.</summary>
    internal void RefreshIcons()
    {
        foreach (EntryPreview preview in entries) preview.ResetIcon();
    }

    /// <summary>Remembers the selected paths so a reload or view switch keeps them.</summary>
    internal void CaptureSelection()
    {
        selectedPaths.Clear();
        foreach (EntryPreview preview in SelectedPreviews)
            selectedPaths.Add(preview.Entry.FullPath);
    }

    internal void RestoreSelection()
    {
        if (selectedPaths.Count == 0)
        {
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (!tileView)
        {
            syncingSelection = true;
            try
            {
                List.SelectedItems?.Clear();
                foreach (EntryPreview preview in entries)
                    if (selectedPaths.Contains(preview.Entry.FullPath)) List.SelectedItems!.Add(preview);
            }
            finally { syncingSelection = false; }
        }
        else ApplyPathSelection();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void ApplySortIndicator(int column, bool descending)
    {
        (NameHeader.Content, ModifiedHeader.Content, TypeHeader.Content, SizeHeader.Content,
            ResolutionHeader.Content, DurationHeader.Content) =
            ("이름", "수정한 날짜", "유형", "크기", "해상도", "재생 시간");
        Button? target = column switch
        {
            1 => ModifiedHeader,
            2 => TypeHeader,
            3 => SizeHeader,
            4 => ResolutionHeader,
            5 => DurationHeader,
            _ => NameHeader
        };
        target.Content = target.Content + (descending ? "  ▼" : "  ▲");
    }

    private void ApplyPathSelection()
    {
        syncingSelection = true;
        try
        {
            List.SelectedItems?.Clear();
            ClearTileSelection();
            foreach (EntryPreview preview in entries)
            {
                if (!selectedPaths.Contains(preview.Entry.FullPath)) continue;
                if (tileView)
                {
                    preview.IsSelected = true;
                    tileSelection.Add(preview);
                }
                else List.SelectedItems!.Add(preview);
            }
        }
        finally { syncingSelection = false; }
    }

    private void ClearTileSelection()
    {
        foreach (EntryPreview preview in tileSelection) preview.IsSelected = false;
        tileSelection.Clear();
    }

    private void RebuildTileRows(bool force = false)
    {
        if (!tileView) return;
        double width = List.Bounds.Width;
        if (width <= 0)
        {
            // Without a measured width the row layout is unknown. Drop the cached
            // rows so the next layout pass rebuilds them from the current entries.
            lastRowCount = -1;
            if (List.ItemsSource is not null) List.ItemsSource = null;
            return;
        }
        int perRow = Math.Max(1, (int)((width - 12) / TileCellWidth));
        int rowCount = entries.Count == 0 ? 0 : (entries.Count + perRow - 1) / perRow;
        if (!force && perRow == lastRowCount && List.ItemsSource is IReadOnlyList<IReadOnlyList<EntryPreview>> existing
            && existing.Count == rowCount) return;

        lastRowCount = perRow;
        var rows = new List<IReadOnlyList<EntryPreview>>(rowCount);
        for (int start = 0; start < entries.Count; start += perRow)
            rows.Add(entries.GetRange(start, Math.Min(perRow, entries.Count - start)));
        List.ItemsSource = rows;
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (tileView || syncingSelection) return;
        selectedPaths.Clear();
        foreach (EntryPreview preview in SelectedPreviews) selectedPaths.Add(preview.Entry.FullPath);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnHeaderClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out int column)) return;
        SortRequested?.Invoke(this, column);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(List);
        if (point.Properties.IsRightButtonPressed)
        {
            EntryPreview? target = PreviewAt(e.Source as Visual);
            if (target is not null && !IsSelected(target))
            {
                SelectSingle(target);
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
            ContextMenuRequested?.Invoke(this, new ExplorerContextRequest(ToScreen(e), target is null));
            e.Handled = true;
            return;
        }

        if (!point.Properties.IsLeftButtonPressed) return;
        dragStart = e;
        dragOrigin = point.Position;
        pressedPreview = PreviewAt(e.Source as Visual);
        if (!tileView) return;

        bool control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (pressedPreview is null)
        {
            if (!control && !shift) ClearSelection();
            anchor = null;
            return;
        }

        if (shift && anchor is not null) SelectRange(anchor, pressedPreview);
        else if (control)
        {
            ToggleTileSelection(pressedPreview);
            anchor = pressedPreview;
        }
        else if (!IsSelected(pressedPreview)) SelectSingle(pressedPreview);
        anchor ??= pressedPreview;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (dragStart is null) return;
        PointerPoint point = e.GetCurrentPoint(List);
        if (!point.Properties.IsLeftButtonPressed) return;
        if (Math.Abs(point.Position.X - dragOrigin.X) < 4 && Math.Abs(point.Position.Y - dragOrigin.Y) < 4) return;

        PointerPressedEventArgs start = dragStart;
        dragStart = null;
        IReadOnlyList<EntryPreview> selected = SelectedPreviews;
        if (selected.Count == 0) return;
        e.Handled = true;
        DragRequested?.Invoke(this, new ExplorerDragRequest(start, selected.Select(item => item.Entry.FullPath).ToArray()));
    }

    /// <summary>Raised when the user starts dragging the selection out of the list.</summary>
    public event EventHandler<ExplorerDragRequest>? DragRequested;

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        dragStart = null;
        pressedPreview = null;
    }

    private void OnDoubleTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        EntryPreview? target = PreviewAt(e.Source as Visual);
        // A row that already disappeared must never open the previous folder.
        if (target is null || !entries.Contains(target)) return;
        if (!IsSelected(target))
        {
            SelectSingle(target);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
        e.Handled = true;
        ActivateRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (tileView && HandleTileKey(e)) return;

        switch (e.Key)
        {
            case Key.Enter:
                ActivateRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                break;
            case Key.Delete:
                CommandRequested?.Invoke(this, ExplorerKeyCommand.Delete);
                e.Handled = true;
                break;
            case Key.F2:
                CommandRequested?.Invoke(this, ExplorerKeyCommand.Rename);
                e.Handled = true;
                break;
            case Key.Back:
                CommandRequested?.Invoke(this, ExplorerKeyCommand.Up);
                e.Handled = true;
                break;
            case Key.Apps:
                ContextMenuRequested?.Invoke(this, new ExplorerContextRequest(CursorScreenPoint(), SelectedCount == 0));
                e.Handled = true;
                break;
            case Key.F10 when e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                ContextMenuRequested?.Invoke(this, new ExplorerContextRequest(CursorScreenPoint(), SelectedCount == 0));
                e.Handled = true;
                break;
        }
    }

    private bool HandleTileKey(KeyEventArgs e)
    {
        if (entries.Count == 0) return false;
        // Alt+Left/Right/Up are window navigation shortcuts, not tile movement.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt) && e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            return false;
        int perRow = Math.Max(1, lastRowCount);
        int current = SelectedPreviews.Count > 0 ? entries.IndexOf(SelectedPreviews[0]) : -1;
        int next = e.Key switch
        {
            Key.Left => current < 0 ? 0 : Math.Max(0, current - 1),
            Key.Right => current < 0 ? 0 : Math.Min(entries.Count - 1, current + 1),
            Key.Up => current < 0 ? 0 : Math.Max(0, current - perRow),
            Key.Down => current < 0 ? 0 : Math.Min(entries.Count - 1, current + perRow),
            Key.Home => 0,
            Key.End => entries.Count - 1,
            _ => -1
        };

        if (next < 0)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.A)
            {
                SelectAll();
                e.Handled = true;
            }
            return false;
        }

        bool control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (!control) ClearTileSelection();
        EntryPreview target = entries[next];
        target.IsSelected = true;
        tileSelection.Add(target);
        anchor = target;
        List.ScrollIntoView(next / Math.Max(1, perRow));
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
        return true;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = DragDropEffects.None;
        string[] paths = DroppedPaths(e);
        if (paths.Length == 0) return;
        string? target = DropTarget(e);
        if (target is null) return;
        bool move = IsMoveDrop(e, paths, target);
        e.DragEffects = move ? DragDropEffects.Move : DragDropEffects.Copy;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        string[] paths = DroppedPaths(e);
        if (paths.Length == 0) return;
        string? target = DropTarget(e);
        if (target is null) return;
        PathsDropped?.Invoke(this, new ExplorerDropRequest(paths, target, IsMoveDrop(e, paths, target)));
        e.Handled = true;
    }

    private static string[] DroppedPaths(DragEventArgs e) =>
        e.DataTransfer?.TryGetFiles() is { Length: > 0 } items
            ? items.Select(item => item.TryGetLocalPath()).OfType<string>().ToArray()
            : [];

    private static bool IsMoveDrop(DragEventArgs e, IReadOnlyList<string> paths, string target)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return true;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) return false;
        string? targetRoot = Path.GetPathRoot(target);
        return paths.All(path => string.Equals(Path.GetPathRoot(path), targetRoot, StringComparison.OrdinalIgnoreCase));
    }

    private string? DropTarget(DragEventArgs e)
    {
        EntryPreview? preview = PreviewAt(e.Source as Visual);
        if (preview is { Entry.IsDirectory: true }) return preview.Entry.FullPath;
        return BackgroundPath;
    }

    /// <summary>The folder that receives a drop on the empty area of the list.</summary>
    internal string? BackgroundPath { get; set; }

    private EntryPreview? PreviewAt(Visual? source)
    {
        for (Visual? visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Control { DataContext: EntryPreview preview }) return preview;
            if (ReferenceEquals(visual, List)) return null;
        }
        return null;
    }

    private bool IsSelected(EntryPreview preview) =>
        tileView ? tileSelection.Contains(preview) : List.SelectedItems?.Contains(preview) == true;

    private void SelectSingle(EntryPreview preview)
    {
        if (!tileView)
        {
            syncingSelection = true;
            try
            {
                List.SelectedItems?.Clear();
                List.SelectedItems?.Add(preview);
            }
            finally { syncingSelection = false; }
            return;
        }

        ClearTileSelection();
        preview.IsSelected = true;
        tileSelection.Add(preview);
    }

    private void ToggleTileSelection(EntryPreview preview)
    {
        if (tileSelection.Remove(preview)) preview.IsSelected = false;
        else
        {
            preview.IsSelected = true;
            tileSelection.Add(preview);
        }
    }

    private void SelectRange(EntryPreview from, EntryPreview to)
    {
        int start = entries.IndexOf(from);
        int end = entries.IndexOf(to);
        if (start < 0 || end < 0) return;
        if (start > end) (start, end) = (end, start);
        if (!tileView)
        {
            syncingSelection = true;
            try
            {
                foreach (EntryPreview preview in entries) preview.IsSelected = false;
                List.SelectedItems?.Clear();
                for (int index = start; index <= end; index++) List.SelectedItems?.Add(entries[index]);
            }
            finally { syncingSelection = false; }
            return;
        }

        ClearTileSelection();
        for (int index = start; index <= end; index++)
        {
            entries[index].IsSelected = true;
            tileSelection.Add(entries[index]);
        }
    }

    private PixelPoint ToScreen(PointerPressedEventArgs e)
    {
        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top is null) return new PixelPoint(0, 0);
        Point position = e.GetPosition(top);
        return top.PointToScreen(position);
    }

    private PixelPoint CursorScreenPoint()
    {
        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top is null) return new PixelPoint(0, 0);
        return List.PointToScreen(new Point(24, 24));
    }
}

/// <summary>A request to open the shell menu at a screen position.</summary>
public sealed record ExplorerContextRequest(PixelPoint ScreenPoint, bool Background);

/// <summary>A request to move files dropped on a folder or the current folder.</summary>
public sealed record ExplorerDropRequest(string[] Paths, string Target, bool Move);

/// <summary>A request to start a drag of the selected paths.</summary>
public sealed record ExplorerDragRequest(PointerPressedEventArgs Start, string[] Paths);

/// <summary>File list shortcuts owned by the window.</summary>
public enum ExplorerKeyCommand
{
    Delete,
    Rename,
    Up
}
