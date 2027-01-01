using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using NKExplorer.Configuration;
using NKExplorer.Core;
using NKExplorer.Diagnostics;
using NKExplorer.FileOperations;
using NKExplorer.Shell;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace NKExplorer.UI;

/// <summary>The Avalonia main window: tabs, navigation, file operations and shell menus.</summary>
public sealed partial class MainWindow : Window
{
    private readonly UserSettings settings;
    private readonly SettingsStore settingsStore;
    private readonly string? transferJournalDirectory;
    private readonly List<ExplorerWorkspace> workspaces = [];
    private readonly DispatcherTimer filterTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private ExplorerTab? filterTargetTab;
    private string filterTargetText = string.Empty;
    private readonly RecentDirectories recentDirectories = new();
    private readonly MoveUndoHistory moveUndoHistory = new();
    private readonly PreviewBitmapStore imageStore;
    private readonly DirectoryIndexCache indexCache = new(action => Dispatcher.UIThread.Post(action));
    private readonly string? initialPath;
    private ExplorerWorkspace? activeWorkspace;
    private StackPanel? recentPanel;
    private bool recentExpanded = true;
    private CancellationTokenSource? contextMenuCancellation;
    private PixelRect normalBounds;
    private bool syncingControls;
    private bool initialTabOpened;
    private bool openingExplorer;
    private bool closing;
    private bool allowClose;
    private TransferCoordinator transferCoordinator = null!;
    private ArchiveCheckWindow? archiveCheckWindow;
    private Task? archiveCheckTask;
    private int archiveCheckRequestVersion;
    private VerificationWindow? verificationWindow;
    private Task? verificationTask;
    private int verificationRequestVersion;
    private bool settingsSaveWarningShown;
    private bool recentSaveWarningShown;
    private Exception? settingsSaveFailure;

    public MainWindow() : this(null) { }

    public MainWindow(string? initialPath) : this(initialPath, null) { }

    /// <summary>Creates a window over an explicit settings store, for tests.</summary>
    internal MainWindow(string? initialPath, SettingsStore? settingsStore)
        : this(initialPath, settingsStore, null)
    {
    }

    /// <summary>Creates a window using settings already loaded by the startup path, avoiding a second read.</summary>
    internal MainWindow(string? initialPath, SettingsStore? settingsStore, UserSettings? preloadedSettings,
        string? transferJournalDirectory = null)
    {
        this.initialPath = initialPath;
        this.settingsStore = settingsStore ?? new SettingsStore();
        this.transferJournalDirectory = transferJournalDirectory;
        InitializeComponent();
        transferCoordinator = new TransferCoordinator(ExecuteTransferAsync, ConfirmBusyCloseAsync,
            CloseAfterTransfers);
        settings = preloadedSettings ?? this.settingsStore.Load();
        AppearanceResources.Apply(this, settings);
        AppearanceResources.ApplyAreaBackgrounds(this, settings);
        imageStore = new PreviewBitmapStore(settings.PreviewCacheSizeMB);
        recentDirectories.SetLimit(settings.RecentLimit);
        if (settings.SaveRecentOnExit) recentDirectories.Restore(this.settingsStore.LoadRecent());
        RestoreWindowPlacement();
        normalBounds = new PixelRect(Position.X, Position.Y, (int)(Width * RenderScale), (int)(Height * RenderScale));
        filterTimer.Tick += async (_, _) =>
        {
            filterTimer.Stop();
            // Apply the text to the view and string captured when typing began, so a
            // focus change during the delay cannot leak the query into another pane.
            ExplorerTab? target = filterTargetTab;
            string text = filterTargetText;
            filterTargetTab = null;
            if (target is { IsDisposed: false }) await target.SetFilterAsync(text);
        };
        indexCache.StateChanged += OnIndexStateChanged;
        Opened += async (_, _) => await InitializeAsync();
        Closing += OnWindowClosing;
        Closed += (_, _) => Cleanup();
        KeyDown += OnWindowKeyDown;
        // A press anywhere in the window dismisses a native shell menu that is
        // still open, including presses a child control already handled.
        AddHandler(PointerPressedEvent, OnWindowPointerPressed,
            Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        PropertyChanged += (_, args) =>
        {
            if (args.Property == WindowStateProperty && WindowState == WindowState.Normal)
                CaptureNormalBounds();
        };
        SizeChanged += (_, _) => { if (WindowState == WindowState.Normal) CaptureNormalBounds(); };
        PositionChanged += (_, _) => { if (WindowState == WindowState.Normal) CaptureNormalBounds(); };
        UpdateViewToggle();
        UpdateHiddenMenu();
        RebuildSidebar();
    }

    private double RenderScale => RenderScaling is > 0 ? RenderScaling : 1;

    private void CaptureNormalBounds()
    {
        if (WindowState != WindowState.Normal) return;
        normalBounds = new PixelRect(Position.X, Position.Y,
            (int)Math.Round(ClientSize.Width * RenderScale), (int)Math.Round(ClientSize.Height * RenderScale));
    }

    internal ExplorerTab? ActiveTab => activeWorkspace?.ActivePane;

    internal ExplorerWorkspace? ActiveWorkspace => activeWorkspace;

    internal IReadOnlyList<ExplorerWorkspace> Workspaces => workspaces;

    private IEnumerable<ExplorerTab> AllPanes => workspaces.SelectMany(workspace => workspace.Panes);

    /// <summary>Exposes the in-memory preferences to the smoke tests only.</summary>
    internal UserSettings SettingsForTests => settings;

    internal TransferCoordinator TransferCoordinator => transferCoordinator;

    internal ArchiveCheckWindow? ArchiveCheckWindowForTests => archiveCheckWindow;

    internal VerificationWindow? VerificationWindowForTests => verificationWindow;

    internal IReadOnlyList<string> RecentItems => recentDirectories.Items;

    internal bool RecentExpanded => recentExpanded;

    internal bool RecentListVisible => recentPanel?.IsVisible == true;

    /// <summary>The visible sidebar headings in display order, for the smoke tests.</summary>
    internal IReadOnlyList<string> SidebarSectionOrder()
    {
        var order = new List<string>();
        foreach (Control child in Sidebar.Children)
        {
            if (child is TextBlock text && text.Classes.Contains("sectionHeader")) order.Add(text.Text ?? string.Empty);
            else if (child is Button button && AutomationProperties.GetName(button) == "최근") order.Add("최근");
        }
        return order;
    }

    private async Task InitializeAsync()
    {
        if (initialTabOpened) return;
        initialTabOpened = true;
        if (DebugLog.StartupFailure is { } logFailure)
            Dialogs.Warn(this, "디버그 로그", $"디버그 로그를 기록할 수 없습니다.\n{DebugLog.DirectoryPath}\n\n{logFailure}");
        if (initialPath is null && settings.TabLayouts.Count > 0)
        {
            foreach (TabLayoutSettings layout in settings.TabLayouts)
            {
                ExplorerWorkspace restored = CreateWorkspace();
                restored.Restore(layout.Paths, layout.ActivePaneIndex);
                workspaces.Add(restored);
            }
            RebuildTabStrip();
            await ActivateWorkspaceAsync(workspaces[Math.Clamp(settings.ActiveTabIndex, 0, workspaces.Count - 1)]);
        }
        else if (initialPath is null && settings.OpenTabs.Count > 0)
        {
            foreach (string path in settings.OpenTabs)
            {
                ExplorerWorkspace restored = CreateWorkspace();
                restored.ActivePane.SetPendingPath(path);
                workspaces.Add(restored);
            }
            RebuildTabStrip();
            await ActivateWorkspaceAsync(workspaces[Math.Clamp(settings.ActiveTabIndex, 0, workspaces.Count - 1)]);
        }
        else
        {
            string start = initialPath ?? settings.LastLocation ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            await AddTabAsync(start);
        }

        if (ActiveTab is { CurrentPath: null } failed)
            await failed.NavigateAsync(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        await ShowTransferRecoveryAsync();
    }

    /// <summary>Shows unconfirmed records left by earlier processes after the initial folder is visible.</summary>
    private async Task ShowTransferRecoveryAsync()
    {
        try
        {
            string directory = transferJournalDirectory ?? TransferJournal.DefaultDirectory;
            IReadOnlyList<TransferRecoveryIssue> issues = await Task.Run(
                () => TransferJournal.FindIncomplete(directory));
            if (issues.Count == 0 || closing) return;
            bool acknowledged = await Dialogs.ShowTransferRecoveryAsync(this, issues);
            if (!acknowledged) return;
            foreach (TransferRecoveryIssue issue in issues)
                TransferJournal.TryAcknowledge(issue);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException
            or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            // Recovery must never prevent the window from opening.
        }
    }

    internal async Task<ExplorerWorkspace> AddTabAsync(string? path)
    {
        ExplorerWorkspace workspace = CreateWorkspace();
        workspaces.Add(workspace);
        await ActivateWorkspaceAsync(workspace);
        // Keep the add button reachable when the tab strip overflows.
        Dispatcher.UIThread.Post(() => NewTabButton.BringIntoView(), DispatcherPriority.Loaded);
        await workspace.ActivePane.NavigateAsync(path ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Dispatcher.UIThread.Post(() => NewTabButton.BringIntoView(), DispatcherPriority.Loaded);
        return workspace;
    }

    /// <summary>Creates one independently navigating pane and wires its window-level commands.</summary>
    private ExplorerTab CreatePane()
    {
        var tab = new ExplorerTab(settings.ShowHiddenFiles, action => Dispatcher.UIThread.Post(action),
            RenderScale, indexCache, path => settings.HighlightRecentFolders && recentDirectories.Contains(path),
            settings.EnableLongPaths, imageStore, moveUndoHistory);
        if (settings.UseTileView) tab.SetTileView(true);
        tab.Preview.ApplyClickSettings(settings.SingleClickOpen, settings.DoubleClickBackgroundUp,
            settings.SingleClickDoubleClickProperties);
        tab.SetTileSize(settings.TileSize, settings.TileItemSpacing);
        tab.StateChanged += OnTabStateChanged;
        tab.LocationChanged += OnTabLocationChanged;
        tab.ActivateSelection += async selected => await OpenSelectionAsync(selected);
        tab.ContextMenuRequested += ShowContextMenu;
        tab.PathsDropped += async (source, request) => await HandlePathsDroppedAsync(source, request);
        tab.DragRequested += async (_, request) => await StartDragAsync(request);
        tab.CommandRequested += async (source, command) =>
        {
            ExplorerWorkspace? workspace = WorkspaceOf(source);
            if (workspace is null) return;
            if (!ReferenceEquals(workspace, activeWorkspace) || !ReferenceEquals(source, ActiveTab))
                await ActivateWorkspaceAsync(workspace, source);
            switch (command)
            {
                case ExplorerKeyCommand.Delete: await DeleteAsync(); break;
                case ExplorerKeyCommand.Rename: await RenameAsync(); break;
                case ExplorerKeyCommand.Properties: await ShowPropertiesAsync(source); break;
                case ExplorerKeyCommand.Up: await GoUpAsync(); break;
            }
        };
        return tab;
    }

    private ExplorerWorkspace? WorkspaceOf(ExplorerTab pane) =>
        workspaces.FirstOrDefault(workspace => workspace.Panes.Contains(pane));

    private ExplorerWorkspace CreateWorkspace()
    {
        ExplorerWorkspace workspace = new(CreatePane);
        workspace.Host = new SplitViewHost(workspace);
        workspace.Changed += () => OnWorkspaceChanged(workspace);
        workspace.PaneAdded += pane =>
        {
            if (ReferenceEquals(workspace, activeWorkspace)) _ = pane.LoadPendingAsync();
        };
        workspace.PaneDiscarded += pane =>
        {
            indexCache.CancelIfOwner(pane);
            pane.StateChanged -= OnTabStateChanged;
            pane.LocationChanged -= OnTabLocationChanged;
        };
        return workspace;
    }

    private void OnWorkspaceChanged(ExplorerWorkspace workspace)
    {
        if (!ReferenceEquals(workspace, activeWorkspace) || closing) return;
        workspace.Host?.Refresh();
        UpdateControls();
        _ = workspace.ActivePane.LoadPendingAsync();
    }

    internal async Task ActivateWorkspaceAsync(ExplorerWorkspace workspace, ExplorerTab? pane = null)
    {
        if (!workspaces.Contains(workspace)) return;
        bool changedWorkspace = !ReferenceEquals(activeWorkspace, workspace);
        activeWorkspace = workspace;
        if (pane is not null) workspace.Select(pane);
        if (changedWorkspace || !ReferenceEquals(ContentHost.Content, workspace.Host)) ContentHost.Content = workspace.Host;
        workspace.Host?.Refresh();
        RebuildTabStrip();
        UpdateControls();
        await LoadWorkspacePanesAsync(workspace);
        workspace.ActivePane.FocusList();
    }

    /// <summary>
    /// Starts the active visible pane first, then loads the remaining visible
    /// panes concurrently; each pane owns its error state and pending load is
    /// shared so duplicate starts are joined rather than re-issued.
    /// </summary>
    private static async Task LoadWorkspacePanesAsync(ExplorerWorkspace workspace)
    {
        ExplorerTab active = workspace.ActivePane;
        Task activeTask = StartPaneLoad(active);
        Task[] others = workspace.Panes.Where(pane => !ReferenceEquals(pane, active))
            .Select(StartPaneLoad).ToArray();
        await Task.WhenAll(others.Append(activeTask));

        static async Task StartPaneLoad(ExplorerTab pane)
        {
            try { await pane.LoadPendingAsync(); }
            catch (Exception) { /* each pane owns its error state */ }
        }
    }

    internal async Task SetSplitCountAsync(int count)
    {
        if (activeWorkspace is not { } workspace) return;
        workspace.SetSplitCount(count);
        await LoadWorkspacePanesAsync(workspace);
        workspace.Host?.Refresh();
        RebuildTabStrip();
        UpdateControls();
    }

    private void RebuildTabStrip()
    {
        TabStrip.Children.Clear();
        foreach (ExplorerWorkspace workspace in workspaces.ToArray())
        {
            ExplorerWorkspace captured = workspace;
            ExplorerTab tab = workspace.ActivePane;
            bool active = ReferenceEquals(workspace, activeWorkspace);
            string title = TabTitle(tab);
            var border = new Border { Classes = { "tab" } };
            if (active) border.Classes.Add("active");
            ToolTip.SetTip(border, tab.CurrentPath ?? tab.PendingPath ?? string.Empty);

            var titleButton = new Button { Content = title, Classes = { "tabTitle" } };
            titleButton.Click += async (_, _) => await ActivateWorkspaceAsync(captured);
            titleButton.PointerPressed += async (_, e) =>
            {
                if (e.GetCurrentPoint(titleButton).Properties.IsMiddleButtonPressed)
                {
                    e.Handled = true;
                    await CloseWorkspaceAsync(captured);
                }
            };
            var close = new Button
            {
                Classes = { "tabClose" },
                Content = new ShapePath { Data = Geometry.Parse("M6 6l12 12M18 6 6 18") },
                IsTabStop = false
            };
            close.Click += async (_, _) => await CloseWorkspaceAsync(captured);

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(titleButton);
            Grid.SetColumn(close, 1);
            row.Children.Add(close);
            border.Child = row;
            TabStrip.Children.Add(border);
        }
    }

    private static string TabTitle(ExplorerTab tab) =>
        tab.CurrentPath is { } current ? ExplorerTab.DisplayName(current)
        : tab.PendingPath is { } pending ? ExplorerTab.DisplayName(pending) : "새 탭";

    private void RefreshTabTitles()
    {
        int index = 0;
        foreach (Control control in TabStrip.Children)
        {
            if (control is not Border border || border.Child is not Grid grid || grid.Children.Count == 0 || grid.Children[0] is not Button title) continue;
            if (index >= workspaces.Count) break;
            ExplorerWorkspace workspace = workspaces[index++];
            title.Content = TabTitle(workspace.ActivePane);
            control.Classes.Set("active", ReferenceEquals(workspace, activeWorkspace));
        }
    }

    internal async Task CloseWorkspaceAsync(ExplorerWorkspace workspace)
    {
        if (!workspaces.Contains(workspace)) return;
        if (workspaces.Count == 1) { Close(); return; }
        int index = workspaces.IndexOf(workspace);
        bool wasActive = ReferenceEquals(workspace, activeWorkspace);
        workspaces.Remove(workspace);
        if (ReferenceEquals(ContentHost.Content, workspace.Host)) ContentHost.Content = null;
        workspace.Dispose();
        if (wasActive)
        {
            activeWorkspace = null;
            ExplorerWorkspace next = workspaces[Math.Clamp(index, 0, workspaces.Count - 1)];
            await ActivateWorkspaceAsync(next);
        }
        else
        {
            RebuildTabStrip();
            UpdateControls();
        }
    }

    private async Task CloseCurrentTabAsync()
    {
        if (activeWorkspace is { } workspace) await CloseWorkspaceAsync(workspace);
    }

    private void OnTabStateChanged(ExplorerTab tab)
    {
        if (ReferenceEquals(tab, ActiveTab)) UpdateControls();
        else if (activeWorkspace is { } workspace && workspace.Panes.Contains(tab)) workspace.Host?.Refresh();
    }

    private void SetTileView(bool enabled)
    {
        settings.UseTileView = enabled;
        foreach (ExplorerTab tab in AllPanes.ToArray()) tab.SetTileView(enabled);
        UpdateViewToggle();
        UpdateControls();
        SaveSettings();
    }

    private void UpdateViewToggle()
    {
        bool tile = settings.UseTileView;
        TileSizeControls.IsVisible = tile;
        TileSmallerButton.IsEnabled = settings.TileSize > 76;
        TileLargerButton.IsEnabled = settings.TileSize < 244;
        ViewToggleButton.Content = new ShapePath { Data = Geometry.Parse(tile ? "M4 6.5h16M4 12h16M4 17.5h16" : "M4 4h7v7H4ZM13 4h7v7h-7ZM4 13h7v7H4ZM13 13h7v7h-7Z") };
        ToolTip.SetTip(ViewToggleButton, tile ? "목록 보기로 전환" : "타일 보기로 전환");
        ListViewMenu.ToggleType = MenuItemToggleType.None;
        TileViewMenu.ToggleType = MenuItemToggleType.None;
    }

    private void OnTileSmaller(object? sender, RoutedEventArgs e) => ChangeTileSize(-24);
    private void OnTileLarger(object? sender, RoutedEventArgs e) => ChangeTileSize(24);

    internal void ChangeTileSize(int delta)
    {
        int size = Math.Clamp(settings.TileSize + delta, 76, 244);
        if (size == settings.TileSize) return;
        settings.TileSize = size;
        AppearanceResources.Apply(this, settings);
        foreach (ExplorerTab tab in AllPanes.ToArray()) tab.SetTileSize(size, settings.TileItemSpacing);
        UpdateViewToggle();
        SaveSettings();
    }

    private void UpdateHiddenMenu()
    {
        HiddenFilesMenu.ToggleType = MenuItemToggleType.CheckBox;
        HiddenFilesMenu.IsChecked = settings.ShowHiddenFiles;
    }

    private void UpdateControls()
    {
        ExplorerTab? tab = ActiveTab;
        syncingControls = true;
        try
        {
            if (!AddressBox.IsFocused) AddressBox.Text = tab?.CurrentPath ?? tab?.PendingPath ?? string.Empty;
            if (!FilterBox.IsFocused) FilterBox.Text = tab?.Filter ?? string.Empty;
        }
        finally { syncingControls = false; }

        BackButton.IsEnabled = tab?.CanGoBack == true;
        ForwardButton.IsEnabled = tab?.CanGoForward == true;
        UpButton.IsEnabled = tab?.CurrentPath is not null;
        bool pathReady = tab?.CurrentPath is not null && tab.IsLoading == false;
        bool indexRunning = indexCache.IsRunning;
        bool indexRunningHere = tab?.CurrentPath is { } indexPath && indexCache.IsRunningForRoot(indexPath);
        bool indexStale = indexCache.IsStaleFor(tab?.CurrentPath);
        OpenExplorerButton.IsEnabled = pathReady && !openingExplorer;
        FavoriteButton.IsEnabled = pathReady;
        IndexButton.IsEnabled = pathReady && (!indexRunning || indexRunningHere);
        FavoriteButton.Classes.Set("starred", tab?.CurrentPath is { } path && IsFavorite(path));
        IndexButton.Classes.Set("stale", indexStale);
        string indexTip = IndexButtonTip(tab, indexRunning, indexRunningHere);
        ToolTip.SetTip(IndexButton, indexTip);
        AutomationProperties.SetName(IndexButton, indexTip);
        StatusText.Text = ComposeStatus(tab);
        SortStatusText.Text = tab is null ? string.Empty :
            $"{tab.SortColumn switch { 1 => "수정한 날짜", 2 => "유형", 3 => "크기", 4 => "해상도", 5 => "재생 시간", _ => "이름" }} 기준 {(tab.SortDescending ? "내림차순" : "오름차순")}" +
            (tab.IsTileView ? "  ·  타일" : "  ·  목록");
        RefreshTabTitles();
        UpdateSplitButtons();
    }

    /// <summary>Highlights how many panes the active workspace currently shows.</summary>
    private void UpdateSplitButtons()
    {
        int count = activeWorkspace?.Panes.Count ?? 1;
        Split1Button.Classes.Set("selected", count == 1);
        Split2Button.Classes.Set("selected", count == 2);
        Split3Button.Classes.Set("selected", count == 3);
    }

    /// <summary>Composes the item count with the state of the session's explicit index.</summary>
    private string ComposeStatus(ExplorerTab? tab)
    {
        if (tab is null) return string.Empty;
        if (tab.IsLoading) return "폴더를 여는 중...";
        if (tab.IsCollectingMetadata) return "미디어 정보를 읽는 중...";
        if (tab.Error is not null) return $"열 수 없습니다: {tab.Error}";

        if (indexCache.IsRunning)
        {
            IndexProgress? progress = indexCache.Progress;
            return progress is null
                ? "인덱싱 준비 중..."
                : $"인덱싱 중… 파일 {progress.FileCount:N0}개 · 폴더 {progress.DirectoryCount:N0}개";
        }

        var parts = new List<string>
        {
            tab.SelectedCount > 0
                ? $"{tab.ItemCount:N0}개 항목  ·  {tab.SelectedCount:N0}개 선택됨"
                : $"{tab.ItemCount:N0}개 항목"
        };
        if (tab.CurrentPath is { } path)
        {
            if (indexCache.FindFor(path) is { } snapshot)
            {
                if (snapshot.GetTotalSize(path) is { } total) parts.Add($"인덱스 {Formatting.Size(total)}");
                if (snapshot.InaccessibleDirectoryCount > 0)
                    parts.Add($"접근 불가 폴더 {snapshot.InaccessibleDirectoryCount:N0}개");
                if (indexCache.IsPointInTime(path)) parts.Add("완료 시점 스냅샷");
            }

            if (indexCache.LastResult is { } result &&
                DirectoryIndexCache.IsUnderOrEqual(path, result.Root))
            {
                switch (result.Outcome)
                {
                    case DirectoryIndexOutcome.Cancelled: parts.Add("인덱싱 취소됨"); break;
                    case DirectoryIndexOutcome.Failed: parts.Add("인덱싱 실패"); break;
                    case DirectoryIndexOutcome.Changed: parts.Add("변경으로 인덱싱 취소됨"); break;
                }
            }
        }
        return string.Join("  ·  ", parts);
    }

    private string IndexButtonTip(ExplorerTab? tab, bool running, bool runningHere)
    {
        if (runningHere) return "이 폴더 인덱싱 취소";
        if (running) return "다른 폴더를 인덱싱하는 중";
        if (tab?.CurrentPath is not { } path) return "폴더를 연 뒤 인덱싱할 수 있습니다";
        if (indexCache.IsStaleFor(path))
            return "변경 감지됨 · 기존 인덱스로 검색 중 · 클릭하여 다시 인덱싱";
        if (indexCache.FindFor(path) is { } snapshot)
            return snapshot.InaccessibleDirectoryCount > 0
                ? $"이 폴더 다시 인덱싱 (접근 불가 폴더 {snapshot.InaccessibleDirectoryCount:N0}개)"
                : "이 폴더 다시 인덱싱";
        if (indexCache.LastResult is { Outcome: DirectoryIndexOutcome.Failed, Message: not null } failure &&
            DirectoryIndexCache.IsUnderOrEqual(path, failure.Root))
            return $"인덱싱 실패: {failure.Message}";
        return "이 폴더와 하위 폴더 인덱싱";
    }

    private void RebuildSidebar()
    {
        Sidebar.Children.Clear();

        AddSection("즐겨찾기");
        foreach (string path in settings.FavoriteFolders)
            AddLocation(Sidebar, ExplorerTab.DisplayName(path), path, NavIcons.Folder, favorite: true);
        if (settings.FavoriteFolders.Count == 0)
            Sidebar.Children.Add(new TextBlock
            {
                Text = "별 버튼으로 현재 폴더를 추가합니다.",
                Classes = { "hint" },
                Margin = new Thickness(10, 0, 8, 4),
                TextWrapping = TextWrapping.Wrap
            });

        AddRecentSection();

        AddSection("빠른 접근");
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        AddLocation(Sidebar, "홈", profile, NavIcons.Home);
        AddLocation(Sidebar, "바탕 화면", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), NavIcons.Desktop);
        AddLocation(Sidebar, "문서", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), NavIcons.Documents);
        AddLocation(Sidebar, "다운로드", Path.Combine(profile, "Downloads"), NavIcons.Downloads);

        AddSection("드라이브");
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
                AddLocation(Sidebar, drive.Name, drive.Name, NavIcons.Drive);
        }
        catch (IOException) { }
    }

    /// <summary>Adds the recent section, whose visibility the user can toggle while the window lives.</summary>
    private void AddRecentSection()
    {
        var header = new Button { Classes = { "sectionToggle" } };
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal };
        var chevron = new ShapePath
        {
            Data = Geometry.Parse(recentExpanded ? NavIcons.ChevronDown : NavIcons.ChevronRight)
        };
        row.Children.Add(chevron);
        row.Children.Add(new TextBlock
        {
            Text = "최근",
            Classes = { "sectionHeader" },
            Margin = new Thickness(6, 0, 0, 0)
        });
        header.Content = row;
        ToolTip.SetTip(header, recentExpanded ? "최근 목록 접기" : "최근 목록 펼치기");
        AutomationProperties.SetName(header, "최근");
        header.Click += (_, _) =>
        {
            recentExpanded = !recentExpanded;
            chevron.Data = Geometry.Parse(recentExpanded ? NavIcons.ChevronDown : NavIcons.ChevronRight);
            ToolTip.SetTip(header, recentExpanded ? "최근 목록 접기" : "최근 목록 펼치기");
            RebuildRecent();
        };
        Sidebar.Children.Add(header);

        recentPanel = new StackPanel();
        Sidebar.Children.Add(recentPanel);
        RebuildRecent();
    }

    /// <summary>Rebuilds only the recent list, so navigation does not requery the drives.</summary>
    private void RebuildRecent()
    {
        if (recentPanel is null) return;
        recentPanel.Children.Clear();
        recentPanel.IsVisible = recentExpanded;
        if (!recentExpanded) return;
        foreach (string path in recentDirectories.Items)
            AddLocation(recentPanel, ExplorerTab.DisplayName(path), path, NavIcons.Folder);
    }

    private void OnTabLocationChanged(ExplorerTab tab, string path)
    {
        indexCache.CancelIfOwner(tab);
        recentDirectories.Record(path);
        RebuildRecent();
        foreach (ExplorerTab open in AllPanes.ToArray()) open.RefreshRecentHighlights();
        if (activeWorkspace is { } workspace && workspace.Panes.Contains(tab)) workspace.Host?.Refresh();
    }

    private void OnIndexStateChanged()
    {
        if (!closing) UpdateControls();
    }

    private void AddSection(string title) =>
        Sidebar.Children.Add(new TextBlock { Text = title, Classes = { "sectionHeader" } });

    private void AddLocation(Panel target, string label, string path, string icon, bool favorite = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var button = new Button { Classes = { "navItem" } };
        ToolTip.SetTip(button, path);
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal };
        row.Children.Add(new ShapePath
        {
            Data = Geometry.Parse(icon),
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        });
        row.Children.Add(new TextBlock { Text = label, Classes = { "label" } });
        button.Content = row;
        button.Click += async (_, _) => { if (ActiveTab is { } tab) await tab.NavigateAsync(path); };
        if (favorite)
        {
            button.ContextRequested += (_, e) =>
            {
                e.Handled = true;
                var menu = new ContextMenu
                {
                    PlacementTarget = button,
                    Placement = PlacementMode.Pointer,
                    PlacementAnchor = PopupAnchor.TopLeft,
                    PlacementGravity = PopupGravity.BottomRight
                };
                var remove = new MenuItem { Header = "즐겨찾기에서 제거" };
                remove.Click += (_, _) =>
                {
                    string normalized = ExplorerTab.NormalizePath(path);
                    settings.FavoriteFolders.RemoveAll(item =>
                        string.Equals(ExplorerTab.NormalizePath(item), normalized, StringComparison.OrdinalIgnoreCase));
                    RebuildSidebar();
                    UpdateControls();
                    SaveSettings();
                };
                menu.Items.Add(remove);
                menu.Open(button);
            };
        }
        target.Children.Add(button);
    }

    private bool IsFavorite(string path)
    {
        string normalized = ExplorerTab.NormalizePath(path);
        return settings.FavoriteFolders.Any(item =>
            string.Equals(ExplorerTab.NormalizePath(item), normalized, StringComparison.OrdinalIgnoreCase));
    }

    private void ToggleFavorite()
    {
        if (ActiveTab?.CurrentPath is not { } path) return;
        string normalized = ExplorerTab.NormalizePath(path);
        int removed = settings.FavoriteFolders.RemoveAll(item =>
            string.Equals(ExplorerTab.NormalizePath(item), normalized, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) settings.FavoriteFolders.Add(normalized);
        RebuildSidebar();
        UpdateControls();
        SaveSettings();
    }

    private async void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        CancelContextMenu();
        PointerUpdateKind kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (ActiveTab is not { } tab) return;
        if (kind == PointerUpdateKind.XButton1Pressed)
        {
            e.Handled = true;
            await tab.GoBackAsync();
        }
        else if (kind == PointerUpdateKind.XButton2Pressed)
        {
            e.Handled = true;
            await tab.GoForwardAsync();
        }
    }

    /// <summary>Starts a new shell-menu request and cancels the previous one.</summary>
    private CancellationTokenSource BeginContextMenuRequest()
    {
        CancellationTokenSource? previous = contextMenuCancellation;
        var cancellation = new CancellationTokenSource();
        contextMenuCancellation = cancellation;
        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }
        return cancellation;
    }

    /// <summary>Dismisses an open native shell menu without touching the worker.</summary>
    private void CancelContextMenu()
    {
        CancellationTokenSource? cancellation = contextMenuCancellation;
        if (cancellation is null) return;
        contextMenuCancellation = null;
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
        cancellation.Dispose();
    }

    private void ShowContextMenu(ExplorerTab tab, ExplorerContextRequest request)
    {
        DebugLog.Event("context-menu", $"Requested background={request.Background}; path={tab.CurrentPath}; " +
            $"screen={request.ScreenPoint}; selected={tab.SelectedCount}.");
        if (tab.CurrentPath is null) return;
        IReadOnlyList<FileEntry> selectedEntries = tab.SelectedLiveEntries();
        string[] selection = selectedEntries.Select(entry => entry.FullPath).ToArray();
        DebugLog.Event("context-menu", $"Resolved selection: {string.Join(" | ", selection)}");
        if (!request.Background && selectedEntries.Count > 0 &&
            !EnsureEntriesAvailable(selectedEntries, "메뉴에서 작업할")) return;
        if (!request.Background && selection.Length > 1 && HasDifferentParents(selection))
        {
            // The Windows shell menu can only host siblings; tell the user instead
            // of letting the shell session fail after a recursive search selection.
            Dialogs.Warn(this, "NKExplorer", "같은 폴더에 있는 항목만 함께 선택할 수 있습니다.");
            return;
        }

        ExplorerWorkspace? workspace = WorkspaceOf(tab);
        var appCommands = new List<ShellContextAppCommand>();
        string[] moveUndoTargets = request.Background
            ? [tab.CurrentPath]
            : selectedEntries.Where(entry => entry.IsDirectory).Select(entry => entry.FullPath).ToArray();
        if (BuildFolderOpenCommands(workspace, tab, request.Background, selectedEntries) is { } folderCommands)
            appCommands.AddRange(folderCommands);
        if (BuildVerificationCommand(tab, request.Background, selectedEntries) is { } verificationCommand)
            appCommands.Add(verificationCommand);
        if (request.Background)
        {
            bool canPaste;
            try { canPaste = WindowsClipboard.TryReadFileDrop(out _, out _); }
            catch (ExternalException) { canPaste = false; }
            appCommands.Add(ShellContextAppCommand.WhenAvailable("붙여넣기",
                () => _ = RunForContextTabAsync(tab, PasteAsync), canPaste, "paste"));
            appCommands.Add(ShellContextAppCommand.WhenAvailable("이동 취소",
                () => _ = UndoMovesAsync(moveUndoTargets), moveUndoTargets.Any(moveUndoHistory.CanUndo)));
        }
        else
        {
            appCommands.Add(new ShellContextAppCommand("이름 변경",
                () => _ = RunForContextTabAsync(tab, RenameAsync),
                selectedEntries.Count == 1 && tab.SelectedEntries().Count == 1, "rename"));
            appCommands.Add(ShellContextAppCommand.WhenAvailable("삭제 취소",
                () => _ = UndoDeleteAsync(tab), tab.CanUndoDeleteSelection));
            appCommands.Add(ShellContextAppCommand.WhenAvailable("이름 바꾸기 취소",
                () => _ = UndoRenameAsync(tab), tab.CanUndoRenameSelection));
            appCommands.Add(ShellContextAppCommand.WhenAvailable("이동 취소",
                () => _ = UndoMovesAsync(moveUndoTargets), moveUndoTargets.Any(moveUndoHistory.CanUndo)));
            appCommands.AddRange(BuildClipboardShellCommands(selection, CopyFilesToClipboard));
            // Route the shell's delete verb through the app so its temporary
            // deleted-row cache and undo remain available for every entry point.
            appCommands.Add(new ShellContextAppCommand("삭제",
                () => _ = RunForContextTabAsync(tab, DeleteAsync), selectedEntries.Count > 0, "delete", Visible: false));
        }

        CancellationTokenSource cancellation = BeginContextMenuRequest();
        try
        {
            if (request.Background)
                ShellContextMenu.ShowBackground(this, tab.CurrentPath, request.ScreenPoint,
                    settings.ContextMenuFavoriteIds, SaveSettings, cancellation.Token, appCommands,
                    settings.ContextMenuFavoriteOrder, settings.ContextMenuFavoriteLabels);
            else if (selection.Length == 0)
                ShellContextMenu.ShowAppOnly(this, request.ScreenPoint, appCommands, settings.ContextMenuFavoriteOrder);
            else
                ShellContextMenu.Show(this, selection,
                    request.ScreenPoint, settings.ContextMenuFavoriteIds, SaveSettings, cancellation.Token,
                    appCommands, settings.ContextMenuFavoriteOrder, settings.ContextMenuFavoriteLabels);
        }
        catch (Exception exception) { ShowError("메뉴를 열 수 없습니다.", exception); }
    }

    private async Task RunForContextTabAsync(ExplorerTab tab, Func<Task> action)
    {
        ExplorerWorkspace? workspace = WorkspaceOf(tab);
        if (workspace is null || tab.IsDisposed) return;
        if (!ReferenceEquals(workspace, activeWorkspace) || !ReferenceEquals(tab, ActiveTab))
            await ActivateWorkspaceAsync(workspace, tab);
        if (!tab.IsDisposed && ReferenceEquals(tab, ActiveTab)) await action();
    }

    /// <summary>
    /// Builds the single root "검증" submenu. A file gets only the file
    /// comparison command; a folder gets the folder comparison command first and
    /// the renamed archive error check second.
    /// </summary>
    internal ShellContextAppCommand? BuildVerificationCommand(ExplorerTab tab, bool background,
        IReadOnlyList<FileEntry> selectedEntries)
    {
        if (background || selectedEntries.Count != 1 || tab.SelectedEntries().Count != 1) return null;
        FileEntry entry = selectedEntries[0];
        if (entry.IsDirectory)
        {
            ShellContextAppCommand? archiveCommand = BuildArchiveCheckCommand(tab, background, selectedEntries);
            if (archiveCommand is null) return null;
            var folderCheck = new ShellContextAppCommand(ContextMenuFavorites.VerifyFolderLabel,
                () => RunVerificationCommand(tab, entry), Tag: ContextMenuFavorites.VerifyFolderId);
            return ShellContextAppCommand.Submenu(ContextMenuFavorites.VerifyLabel,
                [folderCheck, archiveCommand], ContextMenuFavorites.VerifyId);
        }
        var fileCheck = new ShellContextAppCommand(ContextMenuFavorites.VerifyFileLabel,
            () => RunVerificationCommand(tab, entry), Tag: ContextMenuFavorites.VerifyFileId);
        return ShellContextAppCommand.Submenu(ContextMenuFavorites.VerifyLabel,
            [fileCheck], ContextMenuFavorites.VerifyId);
    }

    /// <summary>
    /// The archive check is a default app command only for exactly one real folder
    /// selected on that item, in single or split views and stale index searches.
    /// </summary>
    internal ShellContextAppCommand? BuildArchiveCheckCommand(ExplorerTab tab, bool background,
        IReadOnlyList<FileEntry> selectedEntries)
    {
        if (background || selectedEntries.Count != 1 || !selectedEntries[0].IsDirectory ||
            tab.SelectedEntries().Count != 1) return null;
        FileEntry folder = selectedEntries[0];
        return new ShellContextAppCommand(ContextMenuFavorites.ArchiveCheckLabel,
            () => RunArchiveCheckCommand(tab, folder), Tag: ContextMenuFavorites.ArchiveCheckId);
    }

    private void RunArchiveCheckCommand(ExplorerTab tab, FileEntry folder)
    {
        if (tab.IsDisposed) return;
        if (!EnsureEntriesAvailable([folder], "검사할")) return;
        _ = ShowArchiveCheckAsync(folder.FullPath);
    }

    private void RunVerificationCommand(ExplorerTab tab, FileEntry entry)
    {
        if (tab.IsDisposed) return;
        if (!EnsureEntriesAvailable([entry], "검사할")) return;
        _ = PromptForVerificationAsync(entry.FullPath, entry.IsDirectory);
    }

    private async Task PromptForVerificationAsync(string source, bool isDirectory)
    {
        string? target = await VerificationPrompt.ShowAsync(this, source, isDirectory);
        if (target is null || closing) return;
        await ShowVerificationAsync(source, target, isDirectory);
    }

    internal void ShowArchiveCheck(string folder) => _ = ShowArchiveCheckAsync(folder);

    internal void ShowVerification(string source, string target, bool isDirectory) =>
        _ = ShowVerificationAsync(source, target, isDirectory);

    /// <summary>
    /// Opens one non-modal verification window. A running check is restored
    /// rather than replaced; a finished window is replaced by the new check.
    /// </summary>
    internal async Task ShowVerificationAsync(string source, string target, bool isDirectory)
    {
        if (closing || string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target)) return;
        int version = ++verificationRequestVersion;
        if (verificationWindow is { } existing)
        {
            if (existing.IsChecking)
            {
                if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
                existing.Activate();
                existing.Focus();
                return;
            }
            verificationWindow = null;
            existing.Close();
        }
        if (verificationTask is { IsCompleted: false } previous)
        {
            try { await previous; }
            catch (Exception) { }
            if (closing || version != verificationRequestVersion) return;
        }
        if (verificationWindow is { IsChecking: true } alreadyOpen)
        {
            alreadyOpen.Activate();
            return;
        }
        var window = new VerificationWindow(source, target, isDirectory, settings.EnableLongPaths);
        verificationWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(verificationWindow, window)) verificationWindow = null;
        };
        window.Show(this);
        verificationTask = window.Completion;
    }

    /// <summary>
    /// Opens one non-modal scan window for the captured folder. A running scan is
    /// restored rather than duplicated; a finished window is replaced. A previous
    /// scan still cancelling is awaited so two scans never overlap.
    /// </summary>
    internal async Task ShowArchiveCheckAsync(string folder)
    {
        if (closing || string.IsNullOrWhiteSpace(folder)) return;
        int version = ++archiveCheckRequestVersion;
        if (archiveCheckWindow is { } existing)
        {
            if (existing.IsScanning)
            {
                if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
                existing.Activate();
                existing.Focus();
                return;
            }
            archiveCheckWindow = null;
            existing.Close();
        }
        if (archiveCheckTask is { IsCompleted: false } previous)
        {
            try { await previous; }
            catch (Exception) { }
            if (closing || version != archiveCheckRequestVersion) return;
        }
        if (archiveCheckWindow is { IsScanning: true } alreadyOpen)
        {
            alreadyOpen.Activate();
            return;
        }
        var window = new ArchiveCheckWindow(folder, settings.EnableLongPaths);
        archiveCheckWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(archiveCheckWindow, window)) archiveCheckWindow = null;
        };
        window.Show(this);
        archiveCheckTask = window.ScanCompletion;
    }

    /// <summary>
    /// App commands exist only when a split workspace has exactly one selected
    /// folder and the request is on that item, never for the background, files,
    /// multiple items or a single view. The target workspace and folder are
    /// captured now so a later focus change cannot redirect the command.
    /// </summary>
    internal IReadOnlyList<ShellContextAppCommand>? BuildFolderOpenCommands(ExplorerWorkspace? workspace,
        ExplorerTab tab, bool background, IReadOnlyList<FileEntry> selectedEntries)
    {
        if (workspace is not { IsSplit: true } || background || selectedEntries.Count != 1 ||
            !selectedEntries[0].IsDirectory || !workspace.Panes.Contains(tab)) return null;
        string folder = selectedEntries[0].FullPath;
        return
        [
            new ShellContextAppCommand("왼쪽 뷰에서 열기",
                () => _ = OpenFolderInPaneAsync(workspace, tab, folder, openInLeft: true)),
            new ShellContextAppCommand("오른쪽 뷰에서 열기",
                () => _ = OpenFolderInPaneAsync(workspace, tab, folder, openInLeft: false))
        ];
    }

    /// <summary>Opens a folder in the left or right target pane captured when the menu was shown.</summary>
    internal async Task OpenFolderInPaneAsync(ExplorerWorkspace workspace, ExplorerTab source, string folder, bool openInLeft)
    {
        if (!workspaces.Contains(workspace) || !workspace.Panes.Contains(source) || source.IsDisposed) return;
        ExplorerTab? target = workspace.TargetForOpen(openInLeft, source);
        if (target is null || target.IsDisposed) return;
        if (!ReferenceEquals(workspace, activeWorkspace))
            await ActivateWorkspaceAsync(workspace, target);
        else
            workspace.Select(target);
        if (target.IsDisposed || !workspaces.Contains(workspace)) return;
        if (!ReferenceEquals(workspace, activeWorkspace))
            await ActivateWorkspaceAsync(workspace, target);
        await target.NavigateAsync(folder);
        if (!target.IsDisposed) target.FocusList();
    }

    private static bool HasDifferentParents(IReadOnlyList<string> paths)
    {
        string? parent = null;
        foreach (string path in paths)
        {
            string? current = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
            if (parent is null) parent = current;
            else if (!string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private async Task StartDragAsync(ExplorerDragRequest request)
    {
        string[] draggedPaths = request.Paths.ToArray();
        IReadOnlyList<FileEntry> selected = ActiveTab?.SelectedLiveEntries() ?? [];
        IReadOnlyList<FileEntry> draggedEntries = selected.Where(entry =>
            draggedPaths.Contains(entry.FullPath, StringComparer.OrdinalIgnoreCase)).ToArray();
        string[] remaining = draggedPaths.Where(path =>
            !draggedEntries.Any(entry => string.Equals(entry.FullPath, path, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (!EnsureEntriesAvailable(draggedEntries, "끌어서 옮길") ||
            !EnsurePathsAvailable(remaining, "끌어서 옮길")) return;
        try
        {
            IDataTransfer? transfer = await WindowsClipboard.BuildFileTransferAsync(this, request.Paths);
            if (transfer is null) return;
            await DragDrop.DoDragDropAsync(request.Start, transfer, DragDropEffects.Copy | DragDropEffects.Move);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        { ShowError("끌어서 옮길 수 없습니다.", exception); }
    }

    private async Task OpenSelectionAsync(ExplorerTab tab)
    {
        IReadOnlyList<FileEntry> selected = tab.SelectedLiveEntries();
        if (selected.Count == 0) return;
        if (!EnsureEntriesAvailable(selected, "열")) return;
        if (selected.Count == 1 && selected[0].IsDirectory) { await tab.NavigateAsync(selected[0].FullPath); return; }
        foreach (FileEntry entry in selected)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(entry.FullPath) { UseShellExecute = true }); }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            { ShowError("항목을 열 수 없습니다.", exception); }
        }
    }

    private async Task ShowPropertiesAsync(ExplorerTab tab)
    {
        IReadOnlyList<FileEntry> selected = tab.SelectedLiveEntries();
        if (selected.Count != 1) return;
        if (!EnsureEntriesAvailable(selected, "속성을 열")) return;
        try { await WindowsProperties.ShowAsync(selected[0].FullPath, Handle); }
        catch (Exception exception) when (exception is Win32Exception or COMException or
            InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        { ShowError("속성을 열 수 없습니다.", exception); }
    }

    private async Task GoUpAsync()
    {
        ExplorerTab? tab = ActiveTab;
        if (tab?.CurrentPath is not { } current) return;
        try
        {
            if (ExplorerTab.ParentPath(current) is { } parent) await tab.NavigateAsync(parent);
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        { ShowError("상위 폴더로 이동할 수 없습니다.", exception); }
    }

    private Task RefreshAsync()
    {
        if (ActiveTab is not { } tab) return Task.CompletedTask;
        // A snapshot taken where no watcher could be created is only as fresh as
        // its completion. Mark it stale while keeping its search results; the
        // user decides when to re-index.
        indexCache.MarkPointInTimeStale(tab.CurrentPath);
        return tab.RefreshAsync();
    }
    private void CopySelection(bool cut)
    {
        IReadOnlyList<FileEntry> selected = ActiveTab?.SelectedLiveEntries() ?? [];
        string action = cut ? "잘라낼" : "복사할";
        if (selected.Count > 0 && !EnsureEntriesAvailable(selected, action)) return;
        string[] paths = selected.Select(entry => entry.FullPath).ToArray();
        CopyFilesToClipboard(paths, cut);
    }

    /// <summary>Routes native copy and cut verbs through the same clipboard as keyboard shortcuts.</summary>
    internal static IReadOnlyList<ShellContextAppCommand> BuildClipboardShellCommands(
        IReadOnlyList<string> selection, Action<IReadOnlyList<string>, bool> copy)
    {
        string[] paths = selection.ToArray();
        return
        [
            new ShellContextAppCommand("복사", () => copy(paths, false), paths.Length > 0, "copy", Visible: false),
            new ShellContextAppCommand("잘라내기", () => copy(paths, true), paths.Length > 0, "cut", Visible: false)
        ];
    }

    private void CopyFilesToClipboard(IReadOnlyList<string> paths, bool cut)
    {
        if (paths.Count == 0) return;
        if (!EnsurePathsAvailable(paths, cut ? "잘라낼" : "복사할")) return;
        try { WindowsClipboard.CopyFiles(paths, cut); }
        catch (ExternalException exception) { ShowError("클립보드에 복사할 수 없습니다.", exception); }
    }

    private void CopyPaths()
    {
        IReadOnlyList<FileEntry> selected = ActiveTab?.SelectedLiveEntries() ?? [];
        string[] paths;
        if (selected.Count > 0)
        {
            if (!EnsureEntriesAvailable(selected, "경로를 복사할")) return;
            paths = selected.Select(entry => entry.FullPath).ToArray();
        }
        else if (ActiveTab?.CurrentPath is { } current)
        {
            if (!Directory.Exists(current))
            {
                Dialogs.Warn(this, "NKExplorer", "현재 폴더를 찾을 수 없어 경로를 복사할 수 없습니다.");
                return;
            }
            paths = [current];
        }
        else return;
        try { WindowsClipboard.SetText(string.Join(Environment.NewLine, paths)); }
        catch (ExternalException exception) { ShowError("경로를 복사할 수 없습니다.", exception); }
    }

    private async Task PasteAsync()
    {
        if (ActiveTab is not { CurrentPath: { } destination } tab) return;
        try
        {
            uint clipboardVersion = WindowsClipboard.SequenceNumber();
            if (!WindowsClipboard.TryReadFileDrop(out string[] paths, out bool move)) return;
            if (!TryBeginTransfer()) return;
            try
            {
                var request = NewTransferRequest(paths, destination, move);
                TransferResult result = await ExecuteTransferAsync(request);
                if (result.IsSuccess && move && clipboardVersion == WindowsClipboard.SequenceNumber())
                    WindowsClipboard.Clear();
                if (!tab.IsDisposed) await tab.ReloadAsync();
            }
            finally { transferCoordinator.End(); }
        }
        catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            transferCoordinator.NoteNonSuccess();
            ShowError("붙여넣기를 완료할 수 없습니다.", exception);
        }
    }

    private bool TryBeginTransfer()
    {
        if (transferCoordinator.TryBegin()) return true;
        Dialogs.Warn(this, "NKExplorer", "작업을 마치고 창을 닫는 중입니다. 새 파일 작업을 시작할 수 없습니다.");
        return false;
    }

    private TransferRequest NewTransferRequest(IReadOnlyList<string> paths, string destination, bool move) =>
        new(Guid.NewGuid(), paths, destination, move, transferJournalDirectory);

    /// <summary>
    /// Runs the independent worker and reports its classified result. A result
    /// that leaves the outcome uncertain keeps its journal for the next launch.
    /// </summary>
    private async Task<TransferResult> ExecuteTransferAsync(TransferRequest request)
    {
        var sourceKinds = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (request.Move)
        {
            foreach (string path in request.Paths)
                sourceKinds[path] = Directory.Exists(path);
        }
        TransferResult result;
        try
        {
            result = await TransferWorker.ExecuteAsync(request);
        }
        catch (Exception exception)
        {
            DebugLog.Exception("transfer", $"Unexpected transfer error id={request.Id}.", exception);
            result = TransferResult.Unknown(exception.Message);
        }
        DebugLog.Event("transfer", $"UI result id={request.Id}, outcome={result.Outcome}, mayHaveChangedFiles={result.MayHaveChangedFiles}, message={result.Message}");

        // Changed snapshots stay searchable, but their index buttons turn red.
        // Only paths the operation may actually have touched are marked.
        if (result.MayHaveChangedFiles) RecordTransferEffects(request, sourceKinds);

        if (result.IsSuccess)
        {
            TransferJournal.TryAcknowledge(request.Id, request.EffectiveJournalDirectory);
            return result;
        }

        transferCoordinator.NoteNonSuccess();
        bool acknowledged = false;
        switch (result.Outcome)
        {
            case TransferOutcome.Cancelled:
                acknowledged = await Dialogs.WarnAsync(this, "NKExplorer",
                    "파일 복사 또는 이동 작업이 취소되었습니다.\n\n대상에 일부만 복사된 파일이 있을 수 있습니다. 원본과 대상을 확인하세요.");
                break;
            case TransferOutcome.Unknown:
                _ = await Dialogs.WarnAsync(this, "NKExplorer",
                    "파일 작업이 완료되었는지 확인할 수 없습니다.\n\n대상에 일부만 복사된 파일이 있을 수 있습니다. 원본과 대상을 확인하세요." +
                    (string.IsNullOrWhiteSpace(result.Message) ? string.Empty : "\n\n" + result.Message));
                break;
            default:
                acknowledged = await Dialogs.WarnAsync(this, "NKExplorer", "파일 작업을 완료할 수 없습니다." +
                    (string.IsNullOrWhiteSpace(result.Message) ? string.Empty : "\n\n" + result.Message));
                break;
        }

        // Only remove a failure or cancellation record after the user actually
        // acknowledged the warning. Closing the warning with X leaves it for
        // the next launch; an uncertain result always keeps its record.
        if (acknowledged && (result.Outcome is TransferOutcome.Cancelled or TransferOutcome.Failed))
            TransferJournal.TryAcknowledge(request.Id, request.EffectiveJournalDirectory);
        return result;
    }

    private void RecordTransferEffects(TransferRequest request, IReadOnlyDictionary<string, bool> sourceKinds)
    {
        var changed = new List<string> { request.Destination };
        if (request.Move)
        {
            changed.AddRange(request.Paths);
            foreach ((string path, bool wasDirectory) in sourceKinds)
            {
                if (!File.Exists(path) && !Directory.Exists(path))
                    indexCache.ExcludeIndexPath(path, wasDirectory);
            }
        }
        indexCache.MarkPathsChanged(changed);
    }

    private Task<bool> ConfirmBusyCloseAsync() => Dialogs.ConfirmAsync(this, "NKExplorer",
        "파일 복사 또는 이동 작업이 진행 중입니다. 작업이 끝나면 NKExplorer를 닫을까요?",
        "완료 후 닫기", "계속 사용");

    private void CloseAfterTransfers()
    {
        if (closing || allowClose) return;
        allowClose = true;
        Close();
    }

    private async Task HandleBusyCloseAsync()
    {
        CloseRequestResult decision = await transferCoordinator.RequestCloseAsync();
        if (decision != CloseRequestResult.CloseNow || closing || allowClose) return;
        allowClose = true;
        Close();
    }

    private static bool PathMatchesEntry(FileEntry entry) =>
        entry.IsDirectory ? Directory.Exists(entry.FullPath) : File.Exists(entry.FullPath);

    private void WarnEntryUnavailable(FileEntry entry, string action) =>
        Dialogs.Warn(this, "NKExplorer",
            $"선택한 항목을 찾을 수 없거나 파일/폴더 유형이 바뀌어 {action} 수 없습니다.\n\n{entry.FullPath}\n\n검색 결과를 다시 확인하세요.");

    /// <summary>Checks only the selected paths immediately before an action, never whole search results.</summary>
    private bool EnsureEntriesAvailable(IReadOnlyList<FileEntry> entries, string action)
    {
        foreach (FileEntry entry in entries)
        {
            if (PathMatchesEntry(entry)) continue;
            WarnEntryUnavailable(entry, action);
            return false;
        }
        return true;
    }

    private bool EnsurePathsAvailable(IReadOnlyList<string> paths, string action)
    {
        foreach (string path in paths)
        {
            if (File.Exists(path) || Directory.Exists(path)) continue;
            Dialogs.Warn(this, "NKExplorer",
                $"선택한 항목을 찾을 수 없어 {action} 수 없습니다.\n\n{path}\n\n검색 결과를 다시 확인하세요.");
            return false;
        }
        return true;
    }

    private void RememberRemovedPath(FileEntry entry)
    {
        indexCache.ExcludeIndexPath(entry.FullPath, entry.IsDirectory);
        indexCache.MarkPathsChanged([entry.FullPath]);
    }

    private async Task DeleteAsync()
    {
        ExplorerTab? tab = ActiveTab;
        FileEntry[] selected = tab?.SelectedLiveEntries().ToArray() ?? [];
        if (selected.Length == 0 || tab is null) return;
        if (!EnsureEntriesAvailable(selected, "삭제할")) return;
        int location = tab.LocationVersion;
        int cacheVersion = tab.DeletionCacheVersion;
        if (!await Dialogs.ConfirmAsync(this, "삭제", $"선택한 {selected.Length:N0}개 항목을 삭제하시겠습니까?")) return;
        if (tab.IsDisposed || tab.LocationVersion != location ||
            !tab.SelectedLiveEntries().Select(entry => entry.FullPath)
                .SequenceEqual(selected.Select(entry => entry.FullPath), StringComparer.OrdinalIgnoreCase)) return;
        if (!EnsureEntriesAvailable(selected, "삭제할")) return;

        foreach (FileEntry entry in selected)
        {
            DebugLog.Event("delete", $"Requested path={entry.FullPath}, directory={entry.IsDirectory}");
            try
            {
                if (!PathMatchesEntry(entry))
                {
                    WarnEntryUnavailable(entry, "삭제할");
                    continue;
                }
                RecycleFileOperations.DeleteResult result = await RecycleFileOperations.RecycleAsync(entry.FullPath, Handle);
                DebugLog.Event("delete", $"Recycle result path={entry.FullPath}, deleted={result.Deleted}, needsConfirmation={result.NeedsConfirmation}");
                if (result.NeedsConfirmation)
                {
                    bool confirmed = await Dialogs.ConfirmAsync(this, "삭제",
                        $"{entry.Name} 을 휴지통에 넣을 수 없습니다. 삭제하면 되돌릴 수 없습니다. 정말로 삭제하시겠습니까? 정말로 삭제하려면 '확인'을 누르세요.",
                        "확인", "취소");
                    if (!confirmed) continue;
                    if (await RecycleFileOperations.DeletePermanentlyAsync(entry.FullPath, Handle))
                    {
                        RememberRemovedPath(entry);
                        if (!tab.IsDisposed && tab.LocationVersion == location) await tab.ReloadAsync();
                    }
                }
                else if (result.Deleted)
                {
                    RememberRemovedPath(entry);
                    if (tab.IsDisposed || tab.LocationVersion != location) continue;
                    if (result.RecycledItem is not null && tab.DeletionCacheVersion == cacheVersion)
                        await tab.RememberDeletedAsync(entry, result.RecycledItem);
                    else await tab.ReloadAsync();
                }
            }
            catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { ShowError("삭제를 완료할 수 없습니다.", exception); }
        }
    }

    private async Task RenameAsync()
    {
        ExplorerTab? tab = ActiveTab;
        IReadOnlyList<FileEntry>? selected = tab?.SelectedLiveEntries();
        if (selected?.Count != 1) return;
        FileEntry entry = selected[0];
        if (!EnsureEntriesAvailable(selected, "이름을 바꿀")) return;
        int location = tab!.LocationVersion;
        string? name = await Dialogs.PromptRenameAsync(this, entry.Name, entry.IsDirectory);
        if (tab is not { IsDisposed: false } || tab.LocationVersion != location ||
            !tab.SelectedLiveEntries().Any(item => string.Equals(item.FullPath, entry.FullPath, StringComparison.OrdinalIgnoreCase))) return;
        if (!PathMatchesEntry(entry))
        {
            WarnEntryUnavailable(entry, "이름을 바꿀");
            return;
        }
        if (name is null || name == entry.Name) return;
        DebugLog.Event("rename", $"Requested path={entry.FullPath}, newName={name}");
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            Dialogs.Warn(this, "이름 바꾸기", "사용할 수 없는 이름입니다.");
            return;
        }
        try
        {
            if (await ShellFileOperations.RenameAsync(entry.FullPath, name, Handle))
            {
                string newPath = Path.Combine(Path.GetDirectoryName(entry.FullPath)!, name);
                indexCache.ExcludeIndexPath(entry.FullPath, entry.IsDirectory);
                indexCache.MarkPathsChanged([entry.FullPath, newPath]);
                if (tab is { IsDisposed: false } && tab.LocationVersion == location)
                {
                    if (File.Exists(newPath) || Directory.Exists(newPath)) tab.RememberRename(entry.FullPath, newPath);
                    await tab.ReloadAsync();
                }
            }
        }
        catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException or ArgumentException)
        { ShowError("이름을 바꿀 수 없습니다.", exception); }
    }

    private async Task UndoDeleteAsync(ExplorerTab tab)
    {
        int location = tab.LocationVersion;
        int cacheVersion = tab.DeletionCacheVersion;
        foreach ((FileEntry entry, RecycleFileOperations.Token token) in tab.SelectedDeletedEntries())
        {
            try
            {
                if (await RecycleFileOperations.RestoreAsync(token, entry.FullPath, Handle))
                {
                    indexCache.UnexcludeIndexPath(entry.FullPath, Directory.Exists(entry.FullPath));
                    indexCache.MarkPathsChanged([entry.FullPath]);
                    if (!tab.IsDisposed && tab.LocationVersion == location && tab.DeletionCacheVersion == cacheVersion)
                        await tab.ForgetDeletedAsync(entry.FullPath);
                }
            }
            catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { ShowError("삭제를 취소할 수 없습니다.", exception); }
        }
    }

    private async Task UndoRenameAsync(ExplorerTab tab)
    {
        int location = tab.LocationVersion;
        foreach ((FileEntry entry, string previousPath) in tab.SelectedRenamedEntries())
        {
            try
            {
                if (!PathMatchesEntry(entry))
                {
                    WarnEntryUnavailable(entry, "이름 바꾸기를 취소할");
                    continue;
                }
                if (!string.Equals(entry.FullPath, previousPath, StringComparison.OrdinalIgnoreCase) &&
                    (File.Exists(previousPath) || Directory.Exists(previousPath)))
                    throw new IOException("이전 이름과 같은 항목이 이미 있습니다.");
                if (await ShellFileOperations.RenameAsync(entry.FullPath, Path.GetFileName(previousPath), Handle))
                {
                    indexCache.ExcludeIndexPath(entry.FullPath, entry.IsDirectory);
                    indexCache.UnexcludeIndexPath(previousPath, entry.IsDirectory);
                    indexCache.MarkPathsChanged([entry.FullPath, previousPath]);
                    if (!tab.IsDisposed && tab.LocationVersion == location)
                    {
                        tab.ForgetRename(entry.FullPath);
                        await tab.ReloadAsync();
                    }
                }
            }
            catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { ShowError("이름 바꾸기를 취소할 수 없습니다.", exception); }
        }
    }

    private async Task CreateFolderAsync()
    {
        if (ActiveTab is not { CurrentPath: { } parent } tab) return;
        try
        {
            string createdPath = await Task.Run(() =>
            {
                for (int number = 1; ; number++)
                {
                    string name = number == 1 ? "새 폴더" : $"새 폴더 ({number})";
                    string path = Path.Combine(parent, name);
                    string nativePath = PathPolicy.IsLongPath(path) ? PathPolicy.ToExtendedPath(path) : path;
                    if (CreateDirectory(nativePath, IntPtr.Zero)) return path;
                    int error = Marshal.GetLastWin32Error();
                    if (error != 183) throw new System.ComponentModel.Win32Exception(error);
                }
            });
            indexCache.MarkPathsChanged([createdPath]);
            if (!tab.IsDisposed) await tab.ReloadAsync();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or ArgumentException)
        { ShowError("폴더를 만들 수 없습니다.", exception); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateDirectoryW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr securityAttributes);

    private IntPtr Handle => TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

    private void FocusAddress()
    {
        AddressBox.Focus();
        AddressBox.SelectAll();
    }

    private async void OnAddressKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (ActiveTab is not { } tab) return;
        await tab.NavigateAsync(AddressBox.Text ?? string.Empty);
        if (tab.Error is null) { tab.FocusList(); UpdateControls(); }
    }

    private void OnFilterTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (syncingControls) return;
        filterTargetTab = ActiveTab;
        filterTargetText = FilterBox.Text ?? string.Empty;
        filterTimer.Stop();
        filterTimer.Start();
    }

    private void OnFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ActiveTab is { } tab)
        {
            tab.FocusList();
            e.Handled = true;
        }
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Source is TextBox) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt) &&
            (e.Key == Key.System || e.Key is Key.Left or Key.Right or Key.Up))
        {
            if (e.Key == Key.System) return;
        }
        switch (e.Key)
        {
            case Key.L when e.KeyModifiers == KeyModifiers.Control:
            case Key.D when e.KeyModifiers == KeyModifiers.Alt:
                FocusAddress(); e.Handled = true; break;
            case Key.F when e.KeyModifiers == KeyModifiers.Control:
                FilterBox.Focus(); FilterBox.SelectAll(); e.Handled = true; break;
            case Key.T when e.KeyModifiers == KeyModifiers.Control:
                e.Handled = true; await AddTabAsync(ActiveTab?.CurrentPath); break;
            case Key.W when e.KeyModifiers == KeyModifiers.Control:
                e.Handled = true; await CloseCurrentTabAsync(); break;
            case Key.Left when e.KeyModifiers == KeyModifiers.Alt:
                e.Handled = true; if (ActiveTab is { } back) await back.GoBackAsync(); break;
            case Key.Right when e.KeyModifiers == KeyModifiers.Alt:
                e.Handled = true; if (ActiveTab is { } forward) await forward.GoForwardAsync(); break;
            case Key.Up when e.KeyModifiers == KeyModifiers.Alt:
                e.Handled = true; await GoUpAsync(); break;
            case Key.F5 when e.KeyModifiers == KeyModifiers.None:
                e.Handled = true; await RefreshAsync(); break;
            case Key.N when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift):
                e.Handled = true; await CreateFolderAsync(); break;
            case Key.C when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift):
                e.Handled = true; CopyPaths(); break;
            case Key.C when e.KeyModifiers == KeyModifiers.Control:
                e.Handled = true; CopySelection(false); break;
            case Key.X when e.KeyModifiers == KeyModifiers.Control:
                e.Handled = true; CopySelection(true); break;
            case Key.V when e.KeyModifiers == KeyModifiers.Control:
                e.Handled = true; await PasteAsync(); break;
            case Key.A when e.KeyModifiers == KeyModifiers.Control:
                e.Handled = true; ActiveTab?.SelectAll(); break;
            case Key.Back when e.KeyModifiers == KeyModifiers.None && e.Source is not TextBox:
                e.Handled = true; await GoUpAsync(); break;
            case Key.Delete when e.KeyModifiers == KeyModifiers.None && e.Source is not ExplorerView:
                e.Handled = true; await DeleteAsync(); break;
            case Key.F2 when e.KeyModifiers == KeyModifiers.None && e.Source is not ExplorerView:
                e.Handled = true; await RenameAsync(); break;
            case Key.OemComma when e.KeyModifiers == KeyModifiers.Control:
                e.Handled = true; await OpenSettingsAsync(); break;
        }
    }

    private void OnNewTab(object? sender, RoutedEventArgs e) => _ = AddTabAsync(ActiveTab?.CurrentPath);
    private async void OnNewFolder(object? sender, RoutedEventArgs e) => await CreateFolderAsync();
    private async void OnCloseTab(object? sender, RoutedEventArgs e) => await CloseCurrentTabAsync();
    private void OnExit(object? sender, RoutedEventArgs e) => Close();
    private void OnCut(object? sender, RoutedEventArgs e) => CopySelection(true);
    private void OnCopy(object? sender, RoutedEventArgs e) => CopySelection(false);
    private async void OnPaste(object? sender, RoutedEventArgs e) => await PasteAsync();
    private void OnCopyPath(object? sender, RoutedEventArgs e) => CopyPaths();
    private async void OnRename(object? sender, RoutedEventArgs e) => await RenameAsync();
    private async void OnDelete(object? sender, RoutedEventArgs e) => await DeleteAsync();
    private void OnSelectAll(object? sender, RoutedEventArgs e) => ActiveTab?.SelectAll();
    private void OnListMode(object? sender, RoutedEventArgs e) => SetTileView(false);
    private void OnTileMode(object? sender, RoutedEventArgs e) => SetTileView(true);
    private async void OnRefresh(object? sender, RoutedEventArgs e) => await RefreshAsync();
    private async void OnToggleHidden(object? sender, RoutedEventArgs e)
    {
        settings.ShowHiddenFiles = !settings.ShowHiddenFiles;
        UpdateHiddenMenu();
        foreach (ExplorerTab tab in AllPanes.ToArray()) await tab.SetShowHiddenAsync(settings.ShowHiddenFiles);
        SaveSettings();
    }
    private async void OnBack(object? sender, RoutedEventArgs e) { if (ActiveTab is { } tab) await tab.GoBackAsync(); }
    private async void OnForward(object? sender, RoutedEventArgs e) { if (ActiveTab is { } tab) await tab.GoForwardAsync(); }
    private async void OnUp(object? sender, RoutedEventArgs e) => await GoUpAsync();
    private void OnFocusAddress(object? sender, RoutedEventArgs e) => FocusAddress();
    private void OnToggleFavorite(object? sender, RoutedEventArgs e) => ToggleFavorite();
    private void OnToggleView(object? sender, RoutedEventArgs e) => SetTileView(!settings.UseTileView);

    private async void OnSettings(object? sender, RoutedEventArgs e) => await OpenSettingsAsync();

    /// <summary>Shows the tabbed preferences dialog and applies an accepted copy.</summary>
    internal async Task OpenSettingsAsync()
    {
        var dialog = new SettingsWindow(settings);
        UserSettings? result = await dialog.ShowDialog<UserSettings?>(this);
        if (result is null) return;
        LongPathEnableResult longPaths = await WindowsLongPaths.ApplyPreferenceAsync(result);
        if (closing) return;
        bool savedRecentBefore = settings.SaveRecentOnExit;
        CopyEditableSettings(result, settings);
        if (!DebugLog.SetEnabled(settings.EnableDebugLogging, out string? logError))
        {
            settings.EnableDebugLogging = false;
            Dialogs.Warn(this, "디버그 로그", $"디버그 로그를 기록할 수 없습니다.\n{DebugLog.DirectoryPath}\n\n{logError}");
        }
        DiagnosticMonitor.StartIfEnabled();
        DebugLog.Event("settings", $"Settings applied; longPaths={settings.EnableLongPaths}, hidden={settings.ShowHiddenFiles}, tile={settings.UseTileView}.");
        await ApplySettingsAsync();
        if (savedRecentBefore && !settings.SaveRecentOnExit)
        {
            // Turning the option off removes the stored history instead of letting
            // a later re-enable resurrect folders the user asked not to keep.
            try { settingsStore.SaveRecent([]); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { ShowError("최근 기록을 지울 수 없습니다.", exception); }
        }
        SaveSettings();
        if (!longPaths.Succeeded)
            Dialogs.Warn(this, "긴 경로 지원", $"{longPaths.Message}\n\n긴 경로 지원은 꺼졌으며 다른 설정은 적용되었습니다.");
        else if (longPaths.Outcome == LongPathEnableOutcome.Enabled)
            Dialogs.Info(this, "긴 경로 지원", "Windows 긴 경로 설정을 켰습니다. 적용하려면 NKExplorer를 다시 시작해 주세요. 다른 실행 중인 앱에는 Windows 재시작이 필요할 수 있습니다.");
    }

    private static void CopyEditableSettings(UserSettings from, UserSettings to)
    {
        to.ShowHiddenFiles = from.ShowHiddenFiles;
        to.UseTileView = from.UseTileView;
        to.FavoriteFolders = [.. from.FavoriteFolders];
        to.ContextMenuFavoriteIds = new HashSet<string>(from.ContextMenuFavoriteIds, StringComparer.OrdinalIgnoreCase);
        to.ContextMenuFavoriteOrder = [.. from.ContextMenuFavoriteOrder];
        to.ContextMenuFavoriteLabels = new Dictionary<string, string>(from.ContextMenuFavoriteLabels, StringComparer.OrdinalIgnoreCase);
        to.AlwaysRunAsAdministrator = from.AlwaysRunAsAdministrator;
        to.EnableDebugLogging = from.EnableDebugLogging;
        to.EnableLongPaths = from.EnableLongPaths;
        to.SingleClickOpen = from.SingleClickOpen;
        to.SingleClickDoubleClickProperties = from.SingleClickDoubleClickProperties;
        to.DoubleClickBackgroundUp = from.DoubleClickBackgroundUp;
        to.PreviewCacheSizeMB = from.PreviewCacheSizeMB;
        to.HighlightRecentFolders = from.HighlightRecentFolders;
        to.SaveRecentOnExit = from.SaveRecentOnExit;
        to.RecentLimit = from.RecentLimit;
        to.FontFamilyName = from.FontFamilyName;
        to.FontSize = from.FontSize;
        to.BoldFont = from.BoldFont;
        to.ListItemSpacing = from.ListItemSpacing;
        to.TileItemSpacing = from.TileItemSpacing;
        to.SidebarItemSpacing = from.SidebarItemSpacing;
        to.TabSpacing = from.TabSpacing;
        to.TabBackground = from.TabBackground;
        to.SidebarBackground = from.SidebarBackground;
        to.ExplorerBackground = from.ExplorerBackground;
        to.NavigationBackground = from.NavigationBackground;
        to.StatusBackground = from.StatusBackground;
        to.RecentFolderBackground = from.RecentFolderBackground;
    }

    /// <summary>Reapplies appearance, spacing, cache and click preferences to every open view.</summary>
    internal async Task ApplySettingsAsync()
    {
        AppearanceResources.Apply(this, settings);
        AppearanceResources.ApplyAreaBackgrounds(this, settings);
        imageStore.SetBudget(settings.PreviewCacheSizeMB);
        recentDirectories.SetLimit(settings.RecentLimit);
        RebuildSidebar();
        UpdateHiddenMenu();
        UpdateViewToggle();
        foreach (ExplorerTab tab in AllPanes.ToArray())
        {
            tab.LongPathsEnabled = settings.EnableLongPaths;
            tab.SetTileView(settings.UseTileView);
            await tab.SetShowHiddenAsync(settings.ShowHiddenFiles);
            tab.RefreshRecentHighlights();
            tab.Preview.ApplyClickSettings(settings.SingleClickOpen, settings.DoubleClickBackgroundUp,
                settings.SingleClickDoubleClickProperties);
            tab.SetTileSize(settings.TileSize, settings.TileItemSpacing);
        }
        foreach (ExplorerWorkspace workspace in workspaces.ToArray()) workspace.Host?.Refresh();
        UpdateControls();
    }

    /// <summary>
    /// Launches Windows Explorer for the confirmed folder. Explorer delegates to an
    /// existing process, so a null or already-exited Process is a normal outcome.
    /// </summary>
    private async void OnOpenExplorer(object? sender, RoutedEventArgs e)
    {
        if (ActiveTab is not { CurrentPath: { } activePath } || ActiveTab.IsLoading || openingExplorer) return;
        openingExplorer = true;
        UpdateControls();
        Exception? failure = null;
        bool timedOut = false;
        try
        {
            await WindowsExplorerLauncher.OpenAsync(activePath);
        }
        catch (TimeoutException)
        {
            timedOut = true;
        }
        catch (Exception exception) when (exception is Win32Exception or COMException or
            InvalidOperationException or ArgumentException or UnauthorizedAccessException or IOException or
            System.Security.SecurityException)
        {
            failure = exception;
        }
        finally
        {
            openingExplorer = false;
            if (!closing) UpdateControls();
        }

        if (closing) return;
        if (timedOut)
            Dialogs.Warn(this, "NKExplorer", "Windows 탐색기 응답이 지연되고 있습니다.");
        else if (failure is not null && IsAccessDenied(failure))
            Dialogs.Warn(this, "NKExplorer",
                "윈도우 기본 탐색기로 열기 권한이 거부되었습니다.\n\n설정 > 일반에서 '항상 관리자 권한으로 실행'을 켜면 다음 실행부터 관리자 권한으로 NKExplorer를 시작합니다.");
        else if (failure is not null)
            ShowError("윈도우 기본 탐색기로 열 수 없습니다.", failure);
    }

    /// <summary>Only a real access-denied failure points at the administrator preference.</summary>
    private static bool IsAccessDenied(Exception failure) =>
        failure is UnauthorizedAccessException ||
        failure is Win32Exception { NativeErrorCode: 5 } ||
        failure is COMException { HResult: unchecked((int)0x80070005) };

    private void OnIndex(object? sender, RoutedEventArgs e)
    {
        if (ActiveTab is not { CurrentPath: { } path } tab || tab.IsLoading) return;
        indexCache.Toggle(path, tab);
        UpdateControls();
    }
    private async void OnAbout(object? sender, RoutedEventArgs e) =>
        await Dialogs.ShowAboutAsync(this, "NKExplorer 정보",
            "NKExplorer\nNyanKatSoft\n\n빠르고 유니코드를 지원하는 Windows 파일 관리자");

    private void RestoreWindowPlacement()
    {
        if (settings.Window is not { } placement || placement.Width < 600 || placement.Height < 400) return;
        PixelRect bounds = new(placement.X, placement.Y, placement.Width, placement.Height);
        bool visible = Screens.All.Any(screen => screen.WorkingArea.Intersects(bounds));
        if (!visible) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(placement.X, placement.Y);
        Width = placement.Width / RenderScale;
        Height = placement.Height / RenderScale;
        normalBounds = bounds;
        if (placement.Maximized) WindowState = WindowState.Maximized;
    }

    private void SaveSettings()
    {
        try
        {
            settingsStore.Save(settings);
            settingsSaveWarningShown = false;
            settingsSaveFailure = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // In-memory settings remain authoritative; warn once per run of failures.
            settingsSaveFailure = exception;
            if (settingsSaveWarningShown) return;
            settingsSaveWarningShown = true;
            Dialogs.Warn(this, "NKExplorer", "설정을 저장할 수 없습니다. 변경 사항은 현재 실행 중에만 유지됩니다.");
        }
    }

    /// <summary>The last settings failure, kept for diagnosis; the UI warns once.</summary>
    internal Exception? SettingsSaveFailure => settingsSaveFailure;

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (closing) return;
        if (!allowClose && (transferCoordinator.IsBusy || transferCoordinator.IsConfirmingClose))
        {
            // Cancel synchronously so the window stays open while the answer is
            // pending. The coordinator serializes duplicate requests and decides
            // whether a finished job lets the real close continue.
            e.Cancel = true;
            _ = HandleBusyCloseAsync();
            return;
        }
        if (WindowState == WindowState.Normal) CaptureNormalBounds();
        settings.LastLocation = ActiveTab?.CurrentPath ?? settings.LastLocation;

        // Save each tab's panes and active pane for split restore. OpenTabs keeps
        // one representative path per tab so older versions can still open it.
        var savedTabs = new List<(List<string> Paths, int ActivePane)>();
        int activeTabIndex = 0;
        foreach (ExplorerWorkspace workspace in workspaces)
        {
            var paths = new List<string>();
            int activePane = 0;
            ExplorerTab active = workspace.ActivePane;
            for (int index = 0; index < workspace.Panes.Count; index++)
            {
                ExplorerTab pane = workspace.Panes[index];
                string? path = pane.CurrentPath ?? pane.PendingPath;
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (ReferenceEquals(pane, active)) activePane = paths.Count;
                paths.Add(path);
            }
            if (paths.Count == 0) continue;
            if (ReferenceEquals(workspace, activeWorkspace)) activeTabIndex = savedTabs.Count;
            savedTabs.Add((paths, Math.Clamp(activePane, 0, paths.Count - 1)));
        }
        settings.OpenTabs = savedTabs.Select(tab => tab.Paths[tab.ActivePane]).ToList();
        settings.ActiveTabIndex = Math.Clamp(activeTabIndex, 0, Math.Max(0, savedTabs.Count - 1));
        settings.TabLayouts = savedTabs.Select(tab => new TabLayoutSettings
        {
            Paths = tab.Paths,
            ActivePaneIndex = tab.ActivePane
        }).ToList();
        settings.Window = new WindowPlacement
        {
            X = normalBounds.X,
            Y = normalBounds.Y,
            Width = normalBounds.Width,
            Height = normalBounds.Height,
            Maximized = WindowState == WindowState.Maximized
        };
        SaveSettings();
        if (settings.SaveRecentOnExit) SaveRecent();
    }

    private void SaveRecent()
    {
        try
        {
            settingsStore.SaveRecent(recentDirectories.Items);
            recentSaveWarningShown = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (recentSaveWarningShown) return;
            recentSaveWarningShown = true;
            Dialogs.Warn(this, "NKExplorer", "최근 기록을 저장할 수 없습니다. 변경 사항은 현재 실행 중에만 유지됩니다.");
        }
    }

    private void Cleanup()
    {
        closing = true;
        if (archiveCheckWindow is { } archiveWindow)
        {
            archiveWindow.CancelScan();
            archiveWindow.Close();
            archiveCheckWindow = null;
        }
        if (verificationWindow is { } verifyWindow)
        {
            verifyWindow.CancelCheck();
            verifyWindow.Close();
            verificationWindow = null;
        }
        CancelContextMenu();
        filterTimer.Stop();
        filterTargetTab = null;
        foreach (ExplorerWorkspace workspace in workspaces.ToArray()) workspace.Dispose();
        workspaces.Clear();
        activeWorkspace = null;
        ContentHost.Content = null;
        indexCache.StateChanged -= OnIndexStateChanged;
        indexCache.Dispose();
        imageStore.Dispose();
    }

    private async void OnSplitClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out int count))
            await SetSplitCountAsync(count);
    }

    /// <summary>Copies or moves dropped paths once, then refreshes every live view that shows either side.</summary>
    internal async Task HandlePathsDroppedAsync(ExplorerTab source, ExplorerDropRequest request)
    {
        MoveUndoHistory.PendingMove? pending = null;
        if (!TryBeginTransfer()) return;
        try
        {
            if (request.Move) pending = MoveUndoHistory.Capture(request.Paths, request.Target);
            await ExecuteTransferAsync(NewTransferRequest(request.Paths, request.Target, request.Move));
            foreach (ExplorerTab pane in AllPanes.ToArray())
            {
                if (pane.IsDisposed || pane.CurrentPath is not { } current) continue;
                bool showsTarget = string.Equals(current, request.Target, StringComparison.OrdinalIgnoreCase);
                bool showsSource = ReferenceEquals(pane, source) || request.Paths.Any(path =>
                    string.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)), current, StringComparison.OrdinalIgnoreCase));
                if (!showsTarget && !showsSource) continue;
                await pane.ReloadAsync();
            }
        }
        catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            transferCoordinator.NoteNonSuccess();
            ShowError("파일 작업을 완료할 수 없습니다.", exception);
        }
        finally
        {
            // Keep the registration until the move history and pane refresh are done;
            // only then may a scheduled close run from End().
            moveUndoHistory.Complete(pending);
            transferCoordinator.End();
        }
    }

    /// <summary>Undo the most recent reversible drag into each selected destination folder.</summary>
    internal async Task UndoMovesAsync(IReadOnlyList<string> folders)
    {
        if (!folders.Any(moveUndoHistory.CanUndo)) return;
        // The entire undo batch is one close-guarded UI job, so closing cannot
        // slip in between individual items of one batch.
        if (!TryBeginTransfer()) return;
        var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string folder in folders)
            {
                MoveUndoHistory.Batch? batch = moveUndoHistory.Begin(folder);
                if (batch is null) continue;
                affected.Add(folder);
                if (PathPolicy.Parent(folder) is { } folderParent) affected.Add(folderParent);
                try
                {
                    foreach (MoveUndoHistory.Item item in batch.Items.ToArray())
                    {
                        if (!MoveUndoHistory.IsSafe(item))
                            throw new IOException("이동한 항목이 변경되었거나 원래 위치에 같은 이름의 항목이 있습니다.");
                        string parent = PathPolicy.Parent(item.OriginalPath)!;
                        affected.Add(parent);
                        TransferResult result = await ExecuteTransferAsync(
                            NewTransferRequest([item.DestinationPath], parent, true));
                        if (!result.IsSuccess) break;
                        if ((File.Exists(item.DestinationPath) || Directory.Exists(item.DestinationPath)) ||
                            (!File.Exists(item.OriginalPath) && !Directory.Exists(item.OriginalPath)))
                            throw new IOException("항목을 원래 위치로 되돌렸는지 확인할 수 없습니다.");
                        indexCache.UnexcludeIndexPath(item.OriginalPath, Directory.Exists(item.OriginalPath));
                        moveUndoHistory.CompleteItem(batch, item);
                    }
                }
                catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException
                    or ArgumentException or NotSupportedException)
                {
                    transferCoordinator.NoteNonSuccess();
                    ShowError("이동을 취소할 수 없습니다.", exception);
                }
                finally { moveUndoHistory.End(batch); }
            }

            foreach (ExplorerTab pane in AllPanes.ToArray())
            {
                if (pane.IsDisposed || pane.CurrentPath is not { } current || !affected.Contains(current)) continue;
                await pane.ReloadAsync();
            }
        }
        finally { transferCoordinator.End(); }
    }

    private void ShowError(string message, Exception exception)
    {
        DebugLog.Exception("ui-error", message, exception);
        Dialogs.Warn(this, "NKExplorer", $"{message}\n\n{exception.Message}");
    }
}
