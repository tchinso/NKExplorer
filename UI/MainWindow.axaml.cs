using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using NKExplorer.Configuration;
using NKExplorer.Core;
using NKExplorer.FileOperations;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace NKExplorer.UI;

/// <summary>The Avalonia main window: tabs, navigation, file operations and shell menus.</summary>
public sealed partial class MainWindow : Window
{
    private readonly UserSettings settings;
    private readonly SettingsStore settingsStore;
    private readonly List<ExplorerTab> tabs = [];
    private readonly DispatcherTimer filterTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly string? initialPath;
    private ExplorerTab? activeTab;
    private CancellationTokenSource? contextMenuCancellation;
    private PixelRect normalBounds;
    private bool syncingControls;
    private bool initialTabOpened;
    private bool closing;
    private bool settingsSaveWarningShown;
    private Exception? settingsSaveFailure;

    public MainWindow() : this(null) { }

    public MainWindow(string? initialPath) : this(initialPath, null) { }

    /// <summary>Creates a window over an explicit settings store, for tests.</summary>
    internal MainWindow(string? initialPath, SettingsStore? settingsStore)
    {
        this.initialPath = initialPath;
        this.settingsStore = settingsStore ?? new SettingsStore();
        InitializeComponent();
        settings = this.settingsStore.Load();
        RestoreWindowPlacement();
        normalBounds = new PixelRect(Position.X, Position.Y, (int)(Width * RenderScale), (int)(Height * RenderScale));
        filterTimer.Tick += async (_, _) =>
        {
            filterTimer.Stop();
            if (activeTab is { } tab) await tab.SetFilterAsync(FilterBox.Text ?? string.Empty);
        };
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

    internal ExplorerTab? ActiveTab => activeTab;

    private async Task InitializeAsync()
    {
        if (initialTabOpened) return;
        initialTabOpened = true;
        if (initialPath is null && settings.OpenTabs.Count > 0)
        {
            foreach (string path in settings.OpenTabs)
            {
                ExplorerTab restored = CreateTab();
                restored.SetPendingPath(path);
                tabs.Add(restored);
            }
            RebuildTabStrip();
            await ActivateTabAsync(tabs[Math.Clamp(settings.ActiveTabIndex, 0, tabs.Count - 1)]);
        }
        else
        {
            string start = initialPath ?? settings.LastLocation ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            await AddTabAsync(start);
        }

        if (ActiveTab is { CurrentPath: null } failed)
            await failed.NavigateAsync(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    private async Task<ExplorerTab> AddTabAsync(string? path)
    {
        ExplorerTab tab = CreateTab();
        tabs.Add(tab);
        await ActivateTabAsync(tab);
        await tab.NavigateAsync(path ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return tab;
    }

    private ExplorerTab CreateTab()
    {
        var tab = new ExplorerTab(settings.ShowHiddenFiles, action => Dispatcher.UIThread.Post(action), RenderScale);
        if (settings.UseTileView) tab.SetTileView(true);
        tab.StateChanged += OnTabStateChanged;
        tab.ActivateSelection += async selected => await OpenSelectionAsync(selected);
        tab.ContextMenuRequested += ShowContextMenu;
        tab.PathsDropped += async (source, request) =>
        {
            try
            {
                if (await ShellFileOperations.CopyAsync(request.Paths, request.Target, request.Move, Handle) && !source.IsDisposed)
                    await source.ReloadAsync();
            }
            catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException or ArgumentException)
            { ShowError("파일 작업을 완료할 수 없습니다.", exception); }
        };
        tab.DragRequested += async (_, request) => await StartDragAsync(request);
        tab.CommandRequested += async (source, command) =>
        {
            if (!ReferenceEquals(source, ActiveTab)) await ActivateTabAsync(source);
            switch (command)
            {
                case ExplorerKeyCommand.Delete: await DeleteAsync(); break;
                case ExplorerKeyCommand.Rename: await RenameAsync(); break;
                case ExplorerKeyCommand.Up: await GoUpAsync(); break;
            }
        };
        return tab;
    }

    private async Task ActivateTabAsync(ExplorerTab tab)
    {
        if (!tabs.Contains(tab)) return;
        bool changed = !ReferenceEquals(activeTab, tab);
        activeTab = tab;
        if (changed || !ReferenceEquals(ContentHost.Content, tab.Preview)) ContentHost.Content = tab.Preview;
        RebuildTabStrip();
        UpdateControls();
        await tab.LoadPendingAsync();
        tab.FocusList();
    }

    private void RebuildTabStrip()
    {
        TabStrip.Children.Clear();
        foreach (ExplorerTab tab in tabs.ToArray())
        {
            ExplorerTab captured = tab;
            bool active = ReferenceEquals(tab, activeTab);
            string title = TabTitle(tab);
            var border = new Border { Classes = { "tab" } };
            if (active) border.Classes.Add("active");
            ToolTip.SetTip(border, tab.CurrentPath ?? tab.PendingPath ?? string.Empty);

            var titleButton = new Button { Content = title, Classes = { "tabTitle" } };
            titleButton.Click += async (_, _) => await ActivateTabAsync(captured);
            titleButton.PointerPressed += async (_, e) =>
            {
                if (e.GetCurrentPoint(titleButton).Properties.IsMiddleButtonPressed)
                {
                    e.Handled = true;
                    await CloseTabAsync(captured);
                }
            };
            var close = new Button
            {
                Classes = { "tabClose" },
                Content = new ShapePath { Data = Geometry.Parse("M6 6l12 12M18 6 6 18") },
                IsTabStop = false
            };
            close.Click += async (_, _) => await CloseTabAsync(captured);

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(titleButton);
            Grid.SetColumn(close, 1);
            row.Children.Add(close);
            border.Child = row;
            TabStrip.Children.Add(border);
        }
        var add = new Button { Classes = { "icon" }, Content = new ShapePath { Data = Geometry.Parse("M12 5v14M5 12h14") }, Width = 28, Height = 28 };
        add.Click += async (_, _) => await AddTabAsync(ActiveTab?.CurrentPath);
        TabStrip.Children.Add(add);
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
            if (index >= tabs.Count) break;
            ExplorerTab tab = tabs[index++];
            title.Content = TabTitle(tab);
            control.Classes.Set("active", ReferenceEquals(tab, activeTab));
        }
    }

    private async Task CloseTabAsync(ExplorerTab tab)
    {
        if (!tabs.Contains(tab)) return;
        if (tabs.Count == 1) { Close(); return; }
        int index = tabs.IndexOf(tab);
        tabs.Remove(tab);
        tab.StateChanged -= OnTabStateChanged;
        if (ReferenceEquals(ContentHost.Content, tab.Preview)) ContentHost.Content = null;
        tab.Dispose();
        ExplorerTab next = tabs[Math.Clamp(index, 0, tabs.Count - 1)];
        activeTab = null;
        await ActivateTabAsync(next);
    }

    private async Task CloseCurrentTabAsync()
    {
        if (ActiveTab is { } tab) await CloseTabAsync(tab);
    }

    private void OnTabStateChanged(ExplorerTab tab)
    {
        if (ReferenceEquals(tab, ActiveTab)) UpdateControls();
    }

    private void SetTileView(bool enabled)
    {
        settings.UseTileView = enabled;
        foreach (ExplorerTab tab in tabs) tab.SetTileView(enabled);
        UpdateViewToggle();
        foreach (ExplorerTab tab in tabs) tab.Preview.RefreshIcons();
        UpdateControls();
        SaveSettings();
    }

    private void UpdateViewToggle()
    {
        bool tile = settings.UseTileView;
        ViewToggleButton.Content = new ShapePath { Data = Geometry.Parse(tile ? "M4 6.5h16M4 12h16M4 17.5h16" : "M4 4h7v7H4ZM13 4h7v7h-7ZM4 13h7v7H4ZM13 13h7v7h-7Z") };
        ToolTip.SetTip(ViewToggleButton, tile ? "목록 보기로 전환" : "타일 보기로 전환");
        ListViewMenu.ToggleType = MenuItemToggleType.None;
        TileViewMenu.ToggleType = MenuItemToggleType.None;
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
        FavoriteButton.Classes.Set("starred", tab?.CurrentPath is { } path && IsFavorite(path));
        StatusText.Text = tab is null ? string.Empty : tab.IsLoading ? "폴더를 여는 중..."
            : tab.Error is not null ? $"열 수 없습니다: {tab.Error}"
            : tab.SelectedCount > 0 ? $"{tab.ItemCount:N0}개 항목  ·  {tab.SelectedCount:N0}개 선택됨"
            : $"{tab.ItemCount:N0}개 항목";
        SortStatusText.Text = tab is null ? string.Empty :
            $"{tab.SortColumn switch { 1 => "수정한 날짜", 2 => "유형", 3 => "크기", _ => "이름" }} 기준 {(tab.SortDescending ? "내림차순" : "오름차순")}" +
            (tab.IsTileView ? "  ·  타일" : "  ·  목록");
        RefreshTabTitles();
    }

    private void RebuildSidebar()
    {
        Sidebar.Children.Clear();
        AddSection("빠른 접근");
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        AddLocation("홈", profile, NavIcons.Home);
        AddLocation("바탕 화면", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), NavIcons.Desktop);
        AddLocation("문서", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), NavIcons.Documents);
        AddLocation("다운로드", Path.Combine(profile, "Downloads"), NavIcons.Downloads);

        AddSection("즐겨찾기");
        foreach (string path in settings.FavoriteFolders)
            AddLocation(ExplorerTab.DisplayName(path), path, NavIcons.Folder, favorite: true);
        if (settings.FavoriteFolders.Count == 0)
            Sidebar.Children.Add(new TextBlock
            {
                Text = "별 버튼으로 현재 폴더를 추가합니다.",
                Classes = { "hint" },
                Margin = new Thickness(10, 0, 8, 4),
                TextWrapping = TextWrapping.Wrap
            });

        AddSection("드라이브");
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
                AddLocation(drive.Name, drive.Name, NavIcons.Drive);
        }
        catch (IOException) { }
    }

    private void AddSection(string title) =>
        Sidebar.Children.Add(new TextBlock { Text = title, Classes = { "sectionHeader" } });

    private void AddLocation(string label, string path, string icon, bool favorite = false)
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
        Sidebar.Children.Add(button);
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

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e) => CancelContextMenu();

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
        if (tab.CurrentPath is null) return;
        CancellationTokenSource cancellation = BeginContextMenuRequest();
        try
        {
            if (request.Background)
                ShellContextMenu.ShowBackground(this, tab.CurrentPath, request.ScreenPoint,
                    settings.ContextMenuFavoriteIds, SaveSettings, cancellation.Token);
            else
                ShellContextMenu.Show(this, tab.SelectedEntries().Select(entry => entry.FullPath).ToArray(),
                    request.ScreenPoint, settings.ContextMenuFavoriteIds, SaveSettings, cancellation.Token);
        }
        catch (Exception exception) { ShowError("메뉴를 열 수 없습니다.", exception); }
    }

    private async Task StartDragAsync(ExplorerDragRequest request)
    {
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
        IReadOnlyList<FileEntry> selected = tab.SelectedEntries();
        if (selected.Count == 0) return;
        if (selected.Count == 1 && selected[0].IsDirectory) { await tab.NavigateAsync(selected[0].FullPath); return; }
        foreach (FileEntry entry in selected)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(entry.FullPath) { UseShellExecute = true }); }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            { ShowError("항목을 열 수 없습니다.", exception); }
        }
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

    private Task RefreshAsync() => ActiveTab?.ReloadAsync() ?? Task.CompletedTask;
    private void CopySelection(bool cut)
    {
        string[] paths = ActiveTab?.SelectedEntries().Select(entry => entry.FullPath).ToArray() ?? [];
        if (paths.Length == 0) return;
        try { WindowsClipboard.CopyFiles(paths, cut); }
        catch (ExternalException exception) { ShowError("클립보드에 복사할 수 없습니다.", exception); }
    }

    private void CopyPaths()
    {
        string[] paths = ActiveTab?.SelectedEntries().Select(entry => entry.FullPath).ToArray() ?? [];
        if (paths.Length == 0 && ActiveTab?.CurrentPath is { } current) paths = [current];
        if (paths.Length == 0) return;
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
            if (await ShellFileOperations.CopyAsync(paths, destination, move, Handle))
            {
                if (move && clipboardVersion == WindowsClipboard.SequenceNumber()) WindowsClipboard.Clear();
                if (!tab.IsDisposed) await tab.ReloadAsync();
            }
        }
        catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException or ArgumentException)
        { ShowError("붙여넣기를 완료할 수 없습니다.", exception); }
    }

    private async Task DeleteAsync()
    {
        ExplorerTab? tab = ActiveTab;
        string[] paths = tab?.SelectedEntries().Select(entry => entry.FullPath).ToArray() ?? [];
        if (paths.Length == 0) return;
        if (!Dialogs.Confirm(this, "삭제", $"선택한 {paths.Length:N0}개 항목을 삭제하시겠습니까?")) return;
        try
        {
            if (await ShellFileOperations.DeleteAsync(paths, Handle) && tab is { IsDisposed: false })
                await tab.ReloadAsync();
        }
        catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException or ArgumentException)
        { ShowError("삭제를 완료할 수 없습니다.", exception); }
    }

    private async Task RenameAsync()
    {
        ExplorerTab? tab = ActiveTab;
        IReadOnlyList<FileEntry>? selected = tab?.SelectedEntries();
        if (selected?.Count != 1) return;
        FileEntry entry = selected[0];
        string? name = Dialogs.Prompt(this, "이름 바꾸기", entry.Name);
        if (name is null || name == entry.Name) return;
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            Dialogs.Warn(this, "이름 바꾸기", "사용할 수 없는 이름입니다.");
            return;
        }
        try
        {
            if (await ShellFileOperations.RenameAsync(entry.FullPath, name, Handle) && tab is { IsDisposed: false })
                await tab.ReloadAsync();
        }
        catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException or ArgumentException)
        { ShowError("이름을 바꿀 수 없습니다.", exception); }
    }

    private async Task CreateFolderAsync()
    {
        if (ActiveTab is not { CurrentPath: { } parent } tab) return;
        try
        {
            await Task.Run(() =>
            {
                for (int number = 1; ; number++)
                {
                    string name = number == 1 ? "새 폴더" : $"새 폴더 ({number})";
                    string path = Path.Combine(parent, name);
                    if (CreateDirectory(path, IntPtr.Zero)) return;
                    int error = Marshal.GetLastWin32Error();
                    if (error != 183) throw new System.ComponentModel.Win32Exception(error);
                }
            });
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
        foreach (ExplorerTab tab in tabs.ToArray()) await tab.SetShowHiddenAsync(settings.ShowHiddenFiles);
        SaveSettings();
    }
    private async void OnBack(object? sender, RoutedEventArgs e) { if (ActiveTab is { } tab) await tab.GoBackAsync(); }
    private async void OnForward(object? sender, RoutedEventArgs e) { if (ActiveTab is { } tab) await tab.GoForwardAsync(); }
    private async void OnUp(object? sender, RoutedEventArgs e) => await GoUpAsync();
    private void OnFocusAddress(object? sender, RoutedEventArgs e) => FocusAddress();
    private void OnToggleFavorite(object? sender, RoutedEventArgs e) => ToggleFavorite();
    private void OnToggleView(object? sender, RoutedEventArgs e) => SetTileView(!settings.UseTileView);
    private void OnAbout(object? sender, RoutedEventArgs e) =>
        Dialogs.Info(this, "NKExplorer 정보", "NKExplorer\nNyanKatSoft\n\n빠르고 유니코드를 지원하는 Windows 파일 관리자");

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
        if (WindowState == WindowState.Normal) CaptureNormalBounds();
        settings.LastLocation = ActiveTab?.CurrentPath ?? settings.LastLocation;
        List<ExplorerTab> openTabs = tabs.Where(tab => tab.CurrentPath is not null || tab.PendingPath is not null).ToList();
        settings.OpenTabs = openTabs.Select(tab => tab.CurrentPath ?? tab.PendingPath!).ToList();
        settings.ActiveTabIndex = Math.Max(0, openTabs.IndexOf(ActiveTab!));
        settings.Window = new WindowPlacement
        {
            X = normalBounds.X,
            Y = normalBounds.Y,
            Width = normalBounds.Width,
            Height = normalBounds.Height,
            Maximized = WindowState == WindowState.Maximized
        };
        SaveSettings();
    }

    private void Cleanup()
    {
        closing = true;
        CancelContextMenu();
        filterTimer.Stop();
        foreach (ExplorerTab tab in tabs.ToArray())
        {
            tab.StateChanged -= OnTabStateChanged;
            tab.Dispose();
        }
        tabs.Clear();
        activeTab = null;
        ContentHost.Content = null;
    }

    private void ShowError(string message, Exception exception) =>
        Dialogs.Warn(this, "NKExplorer", $"{message}\n\n{exception.Message}");
}
