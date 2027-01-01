using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Runtime.InteropServices;
using NKExplorer.Diagnostics;

namespace NKExplorer.UI;

/// <summary>
/// Virtualized details and tile presentation of one folder. Details mode uses the
/// list's own extended selection; tiles keep a file-level selection so rows of
/// tiles can stay virtualized.
/// </summary>
public sealed partial class ExplorerView : UserControl
{
    /// <summary>The width of one tile cell including its horizontal spacing.</summary>
    internal double TileCellWidth { get; private set; } = 140;

    internal void SetTileCellWidth(double width)
    {
        if (width <= 0 || Math.Abs(width - TileCellWidth) < 0.01) return;
        TileCellWidth = width;
        RebuildTileRows(force: true);
    }
    private IReadOnlyList<EntryPreview> entries = Array.Empty<EntryPreview>();
    private readonly HashSet<EntryPreview> tileSelection = [];
    private readonly HashSet<string> selectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private DataTemplate? detailsTemplate;
    private DataTemplate? tileRowTemplate;
    private EntryPreview? anchor;
    private EntryPreview? pressedPreview;
    private PointerPressedEventArgs? dragStart;
    private PointerPressedEventArgs? lastPress;
    private Point dragOrigin;
    private bool tileView;
    private bool syncingSelection;
    private int lastRowCount = -1;
    private bool singleClickOpen;
    private bool singleClickDoubleClickProperties;
    private bool doubleClickBackgroundUp;
    private readonly DispatcherTimer singleClickTimer = new();
    private EntryPreview? pendingOpenPreview;
    private const string DefaultDetailsColumns = "*,150,110,100,110,90";
    private string visibleColumns = DefaultDetailsColumns;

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
        List.AddHandler(PointerCaptureLostEvent, OnPointerCaptureLost, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        // Rows and tiles handle the pointer themselves, so the gesture must be
        // observed even when a container reports the event as handled.
        List.AddHandler(DoubleTappedEvent, OnDoubleTapped,
            Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        List.KeyDown += OnListKeyDown;
        List.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        List.AddHandler(DragDrop.DropEvent, OnDrop);
        DragDrop.SetAllowDrop(List, true);
        List.SizeChanged += (_, _) =>
        {
            RebuildTileRows();
            UpdateDetailsColumns();
        };
        List.ContainerPrepared += (_, args) =>
        {
            // Full-width details already use the XAML default columns; posting a
            // job for every prepared container is pure overhead in that common case.
            if (visibleColumns == DefaultDetailsColumns) return;
            Dispatcher.UIThread.Post(() => ApplyDetailColumnsTo(args.Container), DispatcherPriority.Loaded);
        };
        singleClickTimer.Tick += (_, _) => CompletePendingOpen();
        UpdateDetailsColumns();
    }

    /// <summary>The currently visible details columns, in header order: name, modified, type, size, resolution, duration.</summary>
    internal IReadOnlyList<bool> VisibleDetailColumns { get; private set; } = [true, true, true, true, true, true];

    internal string DetailsColumnsText => visibleColumns;

    /// <summary>
    /// Narrows the details layout by hiding playback time, resolution, type,
    /// modified date and finally size; the name column always remains and wide
    /// views restore all six columns.
    /// </summary>
    private void UpdateDetailsColumns()
    {
        double width = List.Bounds.Width;
        bool size = true, modified = true, type = true, resolution = true, duration = true;
        const double nameMinimum = 160;
        bool Fits() => width <= 0 || width >= nameMinimum + (size ? 100 : 0) + (modified ? 150 : 0) +
            (type ? 110 : 0) + (resolution ? 110 : 0) + (duration ? 90 : 0);
        if (!Fits()) duration = false;
        if (!Fits()) resolution = false;
        if (!Fits()) type = false;
        if (!Fits()) modified = false;
        if (!Fits()) size = false;
        string text = $"*{(modified ? ",150" : ",0")}{(type ? ",110" : ",0")}{(size ? ",100" : ",0")}" +
            $"{(resolution ? ",110" : ",0")}{(duration ? ",90" : ",0")}";
        ModifiedHeader.IsVisible = modified;
        TypeHeader.IsVisible = type;
        SizeHeader.IsVisible = size;
        ResolutionHeader.IsVisible = resolution;
        DurationHeader.IsVisible = duration;
        if (text == visibleColumns && headerApplied) return;
        visibleColumns = text;
        VisibleDetailColumns = [true, modified, type, size, resolution, duration];
        headerApplied = true;
        ApplyDetailColumns();
    }

    private bool headerApplied;

    private void ApplyDetailColumns()
    {
        HeaderGrid.ColumnDefinitions = new ColumnDefinitions(visibleColumns);
        foreach (Grid grid in List.GetVisualDescendants().OfType<Grid>().Where(grid => grid.Classes.Contains("detailGrid")))
            ApplyDetailColumns(grid);
    }

    private void ApplyDetailColumnsTo(Control? container)
    {
        if (container is null) return;
        if (container is Grid self && self.Classes.Contains("detailGrid")) ApplyDetailColumns(self);
        foreach (Grid grid in container.GetVisualDescendants().OfType<Grid>().Where(grid => grid.Classes.Contains("detailGrid")))
            ApplyDetailColumns(grid);
    }

    /// <summary>Only replaces column definitions when they actually differ, avoiding layout churn.</summary>
    private void ApplyDetailColumns(Grid grid)
    {
        if (grid.Tag is string applied && applied == visibleColumns) return;
        grid.ColumnDefinitions = new ColumnDefinitions(visibleColumns);
        grid.Tag = visibleColumns;
    }

    /// <summary>How long a single click waits to tell an open from a double-click command.</summary>
    internal TimeSpan SingleClickDelay { get; set; } = TimeSpan.FromMilliseconds(GetDoubleClickTime());

    internal bool SingleClickOpenActive => singleClickOpen;

    internal bool DoubleClickBackgroundUpActive => doubleClickBackgroundUp;

    internal bool HasPendingSingleClickOpen => pendingOpenPreview is not null;

    /// <summary>Applies the click preferences shared by details and tile views.</summary>
    internal void ApplyClickSettings(bool openOnSingleClick, bool upOnBackgroundDoubleClick,
        bool propertiesOnDoubleClick = false)
    {
        singleClickOpen = openOnSingleClick;
        doubleClickBackgroundUp = upOnBackgroundDoubleClick;
        singleClickDoubleClickProperties = propertiesOnDoubleClick;
        if (!singleClickOpen) CancelPendingOpen();
    }

    /// <summary>Simulates the release of a single click for tests without a pointer device.</summary>
    internal void ScheduleOpenForTests(EntryPreview preview)
    {
        if (!entries.Contains(preview)) return;
        SchedulePendingOpen(preview);
    }

    /// <summary>Fires the pending single-click open immediately, as the delay timer would.</summary>
    internal void CompletePendingOpenForTests() => CompletePendingOpen();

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
        CancelPendingOpen();
        dragStart = null;
        lastPress = null;
        syncingSelection = true;
        try
        {
            entries = value;
            anchor = null;
            pressedPreview = null;
            // Previews of the previous folder must not keep selection flags or
            // stay aliased by the rows that are about to be replaced.
            ClearTileSelection();
            if (!tileView)
            {
                List.ItemsSource = entries;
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
        CancelPendingOpen();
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
        CancelPendingOpen();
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
        if (entries is PreviewEntryList lazy)
        {
            foreach (EntryPreview preview in lazy.CreatedPreviews) preview.ResetIcon();
            return;
        }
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
                if (entries is PreviewEntryList lazy)
                {
                    foreach (int index in lazy.FindIndexes(selectedPaths))
                        List.SelectedItems!.Add(lazy[index]);
                }
                else
                {
                    foreach (EntryPreview preview in entries)
                        if (selectedPaths.Contains(preview.Entry.FullPath)) List.SelectedItems!.Add(preview);
                }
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
        if (selectedPaths.Count == 0) return;
        syncingSelection = true;
        try
        {
            List.SelectedItems?.Clear();
            ClearTileSelection();
            if (entries is PreviewEntryList lazy)
            {
                foreach (int index in lazy.FindIndexes(selectedPaths))
                {
                    EntryPreview preview = lazy[index];
                    if (tileView)
                    {
                        preview.IsSelected = true;
                        tileSelection.Add(preview);
                    }
                    else List.SelectedItems!.Add(preview);
                }
            }
            else
            {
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
        }
        finally { syncingSelection = false; }
    }

    private void ClearTileSelection()
    {
        foreach (EntryPreview preview in tileSelection) preview.IsSelected = false;
        tileSelection.Clear();
    }

    /// <summary>Finds a preview without scanning a large lazy list when it carries a generation.</summary>
    private int IndexOfPreview(EntryPreview preview)
    {
        if (entries is PreviewEntryList lazy) return lazy.IndexOf(preview);
        for (int index = 0; index < entries.Count; index++)
            if (ReferenceEquals(entries[index], preview)) return index;
        return -1;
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
        if (!force && perRow == lastRowCount && List.ItemsSource is TileRowList existing && existing.Matches(entries, perRow))
            return;

        lastRowCount = perRow;
        List.ItemsSource = new TileRowList(entries, perRow);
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
            DebugLog.Event("input", $"Right pointer press; source={e.Source?.GetType().FullName}; position={point.Position}; path={BackgroundPath}.");
            CancelPendingOpen();
            EntryPreview? target = PreviewAt(e.Source as Visual);
            DebugLog.Event("input", $"Right pointer target={target?.FullPath ?? "(background)"}; selected={SelectedCount}.");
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
        EntryPreview? pressed = PreviewAt(e.Source as Visual);
        if (pressed is not null && TryBeginSingleClickDoubleClickAction(pressed))
        {
            // The second press of a double click cancels the reserved open and
            // turns the gesture into the configured command.
            e.Handled = true;
            return;
        }

        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            CancelPendingOpen();
        dragStart = e;
        dragOrigin = point.Position;
        pressedPreview = pressed;
        lastPress = pressed is null ? null : e;
        if (pressed is null) dragStart = null;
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
        PointerPoint point = e.GetCurrentPoint(List);
        if (dragStart is null)
        {
            SelectHoveredPreview(PreviewAt(e.Source as Visual), e.Pointer.Type, e.KeyModifiers,
                point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed ||
                point.Properties.IsMiddleButtonPressed || point.Properties.IsXButton1Pressed ||
                point.Properties.IsXButton2Pressed);
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        if (Math.Abs(point.Position.X - dragOrigin.X) < 4 && Math.Abs(point.Position.Y - dragOrigin.Y) < 4) return;

        PointerPressedEventArgs start = dragStart;
        dragStart = null;
        lastPress = null;
        CancelPendingOpen();
        IReadOnlyList<EntryPreview> selected = SelectedPreviews.Where(item => !item.IsDeleted).ToArray();
        if (selected.Count == 0) return;
        e.Handled = true;
        DragRequested?.Invoke(this, new ExplorerDragRequest(start, selected.Select(item => item.Entry.FullPath).ToArray()));
    }

    /// <summary>Selects a hovered item in single-click mode without disturbing a drag or multi-selection gesture.</summary>
    internal void SelectHoveredPreview(EntryPreview? preview, PointerType pointerType,
        KeyModifiers modifiers, bool buttonPressed)
    {
        if (!singleClickOpen || pendingOpenPreview is not null || pointerType != PointerType.Mouse ||
            modifiers != KeyModifiers.None || buttonPressed || preview is null || IsSelected(preview) ||
            IndexOfPreview(preview) < 0) return;

        SelectSingle(preview);
        anchor = preview;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised when the user starts dragging the selection out of the list.</summary>
    public event EventHandler<ExplorerDragRequest>? DragRequested;

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        PointerPressedEventArgs? start = lastPress;
        EntryPreview? releasedOver = PreviewAt(e.Source as Visual);
        bool wasDragCandidate = dragStart is not null;
        dragStart = null;
        lastPress = null;
        pressedPreview = null;
        if (!singleClickOpen || !wasDragCandidate || start is null) return;
        if (!ReferenceEquals(e.Pointer, start.Pointer) || e.InitialPressMouseButton != MouseButton.Left) return;
        if (start.KeyModifiers.HasFlag(KeyModifiers.Control) || start.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        if (releasedOver is null || !entries.Contains(releasedOver)) return;
        // Schedule only when the release stays on the item the press started on.
        if (PreviewAt(start.Source as Visual) is not EntryPreview pressed || !ReferenceEquals(pressed, releasedOver)) return;
        SchedulePendingOpen(releasedOver);
    }

    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        CancelPendingOpen();
        dragStart = null;
        lastPress = null;
        pressedPreview = null;
    }

    private void SchedulePendingOpen(EntryPreview preview)
    {
        CancelPendingOpen();
        pendingOpenPreview = preview;
        singleClickTimer.Interval = SingleClickDelay;
        singleClickTimer.Start();
    }

    /// <summary>Consumes a reserved single-click open as the configured command for that item.</summary>
    private bool TryBeginSingleClickDoubleClickAction(EntryPreview pressed)
    {
        if (!singleClickOpen || !ReferenceEquals(pendingOpenPreview, pressed)) return false;
        CancelPendingOpen();
        dragStart = null;
        lastPress = null;
        pressedPreview = null;
        if (!IsSelected(pressed) || SelectedCount != 1)
        {
            SelectSingle(pressed);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
        CommandRequested?.Invoke(this, singleClickDoubleClickProperties
            ? ExplorerKeyCommand.Properties : ExplorerKeyCommand.Rename);
        return true;
    }

    internal bool ActionFromSecondPressForTests(EntryPreview preview) => TryBeginSingleClickDoubleClickAction(preview);

    private void CancelPendingOpen()
    {
        singleClickTimer.Stop();
        pendingOpenPreview = null;
    }

    private void CompletePendingOpen()
    {
        singleClickTimer.Stop();
        EntryPreview? preview = pendingOpenPreview;
        pendingOpenPreview = null;
        if (preview is null || !entries.Contains(preview)) return;
        ActivateRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnDoubleTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        EntryPreview? target = PreviewAt(e.Source as Visual);
        if (target is null)
        {
            if (doubleClickBackgroundUp && IsEmptyBackground(e.Source as Visual))
            {
                e.Handled = true;
                CommandRequested?.Invoke(this, ExplorerKeyCommand.Up);
            }
            return;
        }
        // In single-click mode the second press already requested the configured command.
        if (singleClickOpen) { e.Handled = true; return; }
        // A row that already disappeared must never open the previous folder.
        if (!entries.Contains(target)) return;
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
        IReadOnlyList<EntryPreview> selectedTile = SelectedPreviews;
        int current = selectedTile.Count > 0 ? IndexOfPreview(selectedTile[0]) : -1;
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
        if (!TryDecideDrop(e, out DropDecision decision))
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }
        e.DragEffects = decision.Move ? DragDropEffects.Move : DragDropEffects.Copy;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (!TryDecideDrop(e, out DropDecision decision)) return;
        PathsDropped?.Invoke(this, new ExplorerDropRequest(DroppedPaths(e), decision.Target!, decision.Move));
        e.Handled = true;
    }

    private bool TryDecideDrop(DragEventArgs e, out DropDecision decision)
    {
        string[] paths = DroppedPaths(e);
        string? target = DropTarget(e);
        DragDropEffects allowed = e.DragEffects;
        if (allowed == DragDropEffects.None) allowed = DragDropEffects.Copy | DragDropEffects.Move;
        decision = DropPolicy.Decide(paths, target, allowed,
            e.KeyModifiers.HasFlag(KeyModifiers.Control), e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        return decision.Allowed;
    }

    private static string[] DroppedPaths(DragEventArgs e) =>
        e.DataTransfer?.TryGetFiles() is { Length: > 0 } items
            ? items.Select(item => item.TryGetLocalPath()).OfType<string>().ToArray()
            : [];

    private string? DropTarget(DragEventArgs e)
    {
        EntryPreview? preview = PreviewAt(e.Source as Visual);
        if (preview is { Entry.IsDirectory: true, IsDeleted: false }) return preview.Entry.FullPath;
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

    /// <summary>True only for the empty list surface, not headers, scrollbars or item padding.</summary>
    private bool IsEmptyBackground(Visual? source)
    {
        for (Visual? visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is ScrollBar or ListBoxItem or Button or TextBox) return false;
            if (ReferenceEquals(visual, List)) return true;
        }
        return false;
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
        int start = IndexOfPreview(from);
        int end = IndexOfPreview(to);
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

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        CancelPendingOpen();
    }

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();
}

/// <summary>A read-only tile row over a slice of the shared preview list; no per-row copies.</summary>
internal sealed class TileRowView : IReadOnlyList<EntryPreview>
{
    private readonly IReadOnlyList<EntryPreview> source;
    private readonly int start;
    private readonly int count;

    internal TileRowView(IReadOnlyList<EntryPreview> source, int start, int count)
    {
        this.source = source;
        this.start = start;
        this.count = Math.Max(0, count);
    }

    public int Count => count;
    public EntryPreview this[int index]
    {
        get
        {
            if ((uint)index >= (uint)count) throw new ArgumentOutOfRangeException(nameof(index));
            return source[start + index];
        }
    }
    public IEnumerator<EntryPreview> GetEnumerator()
    {
        for (int index = 0; index < count; index++) yield return source[start + index];
    }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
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
    Properties,
    Up
}
