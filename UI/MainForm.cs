using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NKExplorer.Configuration;
using NKExplorer.Core;
using NKExplorer.FileOperations;
using NKExplorer.Shell;

namespace NKExplorer.UI;

public sealed class MainForm : Form
{
    private readonly SettingsStore settingsStore = new();
    private readonly UserSettings settings;
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill, ShowToolTips = true };
    private readonly TreeView navigationTree = new() { Dock = DockStyle.Fill, HideSelection = false, BorderStyle = BorderStyle.None, ShowNodeToolTips = true };
    private readonly TextBox address = new() { Dock = DockStyle.Fill, Margin = new Padding(3, 6, 3, 3), PlaceholderText = "폴더 경로" };
    private readonly TextBox filter = new() { Dock = DockStyle.Fill, Margin = new Padding(3, 6, 3, 3), PlaceholderText = "이 폴더에서 찾기" };
    private readonly ToolStripStatusLabel status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Button back = NavigationButton("←", "뒤로");
    private readonly Button forward = NavigationButton("→", "앞으로");
    private readonly Button up = NavigationButton("↑", "상위 폴더");
    private readonly Button favorite = NavigationButton("☆", "즐겨찾기 전환");
    private readonly System.Windows.Forms.Timer filterTimer = new() { Interval = 150 };
    private readonly ToolTip toolTip = new();
    private readonly string? initialPath;
    private ToolStripMenuItem hiddenMenu = null!;
    private ToolStripMenuItem listViewMenu = null!;
    private ToolStripMenuItem tileViewMenu = null!;
    private bool syncingControls;
    private bool initialTabOpened;
    private bool restoringTabs;
    private ExplorerTab? displayedTab;

    public MainForm(string? initialPath = null)
    {
        this.initialPath = initialPath;
        settings = settingsStore.Load();
        Text = "NKExplorer";
        MinimumSize = new Size(700, 420);
        Size = new Size(1180, 760);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        RestoreWindowPlacement();

        var menu = CreateMenu();
        var navigation = CreateNavigationBar();
        var statusBar = new StatusStrip();
        statusBar.Items.Add(status);
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Size = new Size(1100, 650),
            FixedPanel = FixedPanel.Panel1,
            Panel1MinSize = 120,
            Panel2MinSize = 350,
            SplitterWidth = 5,
            SplitterDistance = 210
        };
        split.Panel1.Controls.Add(navigationTree);
        split.Panel2.Controls.Add(tabs);
        Controls.Add(split);
        Controls.Add(statusBar);
        Controls.Add(navigation);
        Controls.Add(menu);
        MainMenuStrip = menu;

        tabs.SelectedIndexChanged += async (_, _) =>
        {
            UpdateControls();
            if (!restoringTabs && CurrentTab is { } tab) await tab.LoadPendingAsync();
        };
        tabs.MouseUp += TabsMouseUp;
        navigationTree.NodeMouseClick += NavigationTreeMouseClick;
        filter.TextChanged += (_, _) =>
        {
            if (syncingControls) return;
            filterTimer.Stop();
            filterTimer.Start();
        };
        filterTimer.Tick += async (_, _) =>
        {
            filterTimer.Stop();
            if (CurrentTab is { } tab) await tab.SetFilterAsync(filter.Text);
        };
        address.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.Handled = true;
            e.SuppressKeyPress = true;
            if (CurrentTab is { } tab)
            {
                await tab.NavigateAsync(address.Text);
                if (tab.Error is null) { tab.FocusList(); UpdateControls(); }
            }
        };
        Shown += async (_, _) =>
        {
            if (initialTabOpened) return;
            initialTabOpened = true;
            RebuildNavigationTree();
            ExplorerTab tab;
            if (initialPath is null && settings.OpenTabs.Count > 0)
            {
                restoringTabs = true;
                try
                {
                    foreach (string path in settings.OpenTabs)
                    {
                        ExplorerTab restored = CreateTab();
                        restored.SetPendingPath(path);
                        tabs.TabPages.Add(restored);
                    }
                    tabs.SelectedIndex = Math.Clamp(settings.ActiveTabIndex, 0, tabs.TabCount - 1);
                    tab = (ExplorerTab)tabs.SelectedTab!;
                }
                finally { restoringTabs = false; }
                UpdateControls();
                await tab.LoadPendingAsync();
            }
            else
            {
                string start = initialPath ?? settings.LastLocation ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                tab = await AddTabAsync(start);
            }
            if (tab.CurrentPath is null)
                await tab.NavigateAsync(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        };
    }

    private ExplorerTab? CurrentTab => tabs.SelectedTab as ExplorerTab;

    private MenuStrip CreateMenu()
    {
        var menu = new MenuStrip();
        var file = new ToolStripMenuItem("파일");
        file.DropDownItems.Add(MenuItem("새 탭", "Ctrl+T", async () => await AddTabAsync(CurrentTab?.CurrentPath)));
        file.DropDownItems.Add(MenuItem("새 폴더", "Ctrl+Shift+N", CreateFolderAsync));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(MenuItem("탭 닫기", "Ctrl+W", () => { CloseCurrentTab(); return Task.CompletedTask; }));
        file.DropDownItems.Add(MenuItem("종료", "", () => { Close(); return Task.CompletedTask; }));

        var edit = new ToolStripMenuItem("편집");
        edit.DropDownItems.Add(MenuItem("잘라내기", "Ctrl+X", () => { CopySelection(true); return Task.CompletedTask; }));
        edit.DropDownItems.Add(MenuItem("복사", "Ctrl+C", () => { CopySelection(false); return Task.CompletedTask; }));
        edit.DropDownItems.Add(MenuItem("붙여넣기", "Ctrl+V", PasteAsync));
        edit.DropDownItems.Add(MenuItem("경로 복사", "Ctrl+Shift+C", () => { CopyPaths(); return Task.CompletedTask; }));
        edit.DropDownItems.Add(new ToolStripSeparator());
        edit.DropDownItems.Add(MenuItem("이름 바꾸기", "F2", RenameAsync));
        edit.DropDownItems.Add(MenuItem("삭제", "Delete", DeleteAsync));
        edit.DropDownItems.Add(MenuItem("모두 선택", "Ctrl+A", () => { CurrentTab?.SelectAll(); return Task.CompletedTask; }));

        var view = new ToolStripMenuItem("보기");
        listViewMenu = new ToolStripMenuItem("목록") { Checked = !settings.UseTileView };
        tileViewMenu = new ToolStripMenuItem("타일") { Checked = settings.UseTileView };
        listViewMenu.Click += (_, _) => SetTileView(false);
        tileViewMenu.Click += (_, _) => SetTileView(true);
        view.DropDownItems.Add(listViewMenu);
        view.DropDownItems.Add(tileViewMenu);
        view.DropDownItems.Add(new ToolStripSeparator());
        view.DropDownItems.Add(MenuItem("새로 고침", "F5", RefreshAsync));
        hiddenMenu = new ToolStripMenuItem("숨김 항목 표시") { Checked = settings.ShowHiddenFiles, CheckOnClick = true };
        hiddenMenu.CheckedChanged += async (_, _) =>
        {
            settings.ShowHiddenFiles = hiddenMenu.Checked;
            foreach (ExplorerTab tab in tabs.TabPages.OfType<ExplorerTab>().ToArray()) await tab.SetShowHiddenAsync(settings.ShowHiddenFiles);
            SaveSettings();
        };
        view.DropDownItems.Add(hiddenMenu);

        var go = new ToolStripMenuItem("이동");
        go.DropDownItems.Add(MenuItem("뒤로", "Alt+←", async () => { if (CurrentTab is { } tab) await tab.GoBackAsync(); }));
        go.DropDownItems.Add(MenuItem("앞으로", "Alt+→", async () => { if (CurrentTab is { } tab) await tab.GoForwardAsync(); }));
        go.DropDownItems.Add(MenuItem("상위 폴더", "Alt+↑", GoUpAsync));
        go.DropDownItems.Add(MenuItem("주소 표시줄", "Ctrl+L", () => { FocusAddress(); return Task.CompletedTask; }));
        go.DropDownItems.Add(MenuItem("즐겨찾기 추가/제거", "", () => { ToggleFavorite(); return Task.CompletedTask; }));

        var help = new ToolStripMenuItem("도움말");
        help.DropDownItems.Add(MenuItem("NKExplorer 정보", "", () =>
        {
            MessageBox.Show(this, "NKExplorer\nNyanKatSoft", "정보", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return Task.CompletedTask;
        }));
        menu.Items.AddRange([file, edit, view, go, help]);
        return menu;
    }

    private static ToolStripMenuItem MenuItem(string text, string shortcut, Func<Task> action)
    {
        var item = new ToolStripMenuItem(text) { ShortcutKeyDisplayString = shortcut };
        item.Click += async (_, _) => await action();
        return item;
    }

    private Control CreateNavigationBar()
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Top, Height = 39, ColumnCount = 7, Padding = new Padding(4, 0, 4, 0) };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 205));
        var refresh = NavigationButton("↻", "새로 고침");
        row.Controls.Add(back, 0, 0);
        row.Controls.Add(forward, 1, 0);
        row.Controls.Add(up, 2, 0);
        row.Controls.Add(address, 3, 0);
        row.Controls.Add(favorite, 4, 0);
        row.Controls.Add(refresh, 5, 0);
        row.Controls.Add(filter, 6, 0);
        back.Click += async (_, _) => { if (CurrentTab is { } tab) await tab.GoBackAsync(); };
        forward.Click += async (_, _) => { if (CurrentTab is { } tab) await tab.GoForwardAsync(); };
        up.Click += async (_, _) => await GoUpAsync();
        favorite.Click += (_, _) => ToggleFavorite();
        refresh.Click += async (_, _) => await RefreshAsync();
        foreach (Button button in new[] { back, forward, up, favorite, refresh }) toolTip.SetToolTip(button, (string)button.Tag!);
        return row;
    }

    private static Button NavigationButton(string text, string description) => new()
    {
        Text = text,
        Tag = description,
        Dock = DockStyle.Fill,
        Margin = new Padding(2, 4, 2, 4),
        TabStop = false,
        FlatStyle = FlatStyle.System
    };

    private async Task<ExplorerTab> AddTabAsync(string? path)
    {
        ExplorerTab tab = CreateTab();
        tabs.TabPages.Add(tab);
        tabs.SelectedTab = tab;
        await tab.NavigateAsync(path ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return tab;
    }

    private ExplorerTab CreateTab()
    {
        var tab = new ExplorerTab(settings.ShowHiddenFiles);
        tab.SetTileView(settings.UseTileView);
        tab.StateChanged += OnTabStateChanged;
        tab.ActivateSelection += async selected => await OpenSelectionAsync(selected);
        tab.ContextMenuRequested += ShowContextMenu;
        tab.PathsDropped += async (source, paths, destination, move) =>
        {
            try { if (await ShellFileOperations.CopyAsync(paths, destination, move, Handle) && !source.IsDisposed) await source.ReloadAsync(); }
            catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException or ArgumentException)
            { ShowError("파일 작업을 완료할 수 없습니다.", exception); }
        };
        return tab;
    }

    private void CloseCurrentTab()
    {
        if (CurrentTab is not { } tab) return;
        if (tabs.TabPages.Count == 1) { Close(); return; }
        tabs.TabPages.Remove(tab);
        tab.Dispose();
        UpdateControls();
    }

    private void TabsMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Middle) return;
        for (int i = 0; i < tabs.TabCount; i++)
        {
            if (!tabs.GetTabRect(i).Contains(e.Location)) continue;
            tabs.SelectedIndex = i;
            CloseCurrentTab();
            break;
        }
    }

    private void OnTabStateChanged(ExplorerTab tab)
    {
        if (tab == CurrentTab) UpdateControls();
    }

    private void SetTileView(bool enabled)
    {
        settings.UseTileView = enabled;
        listViewMenu.Checked = !enabled;
        tileViewMenu.Checked = enabled;
        foreach (ExplorerTab tab in tabs.TabPages.OfType<ExplorerTab>()) tab.SetTileView(enabled);
        SaveSettings();
    }

    private void UpdateControls()
    {
        ExplorerTab? tab = CurrentTab;
        bool tabChanged = !ReferenceEquals(displayedTab, tab);
        if (tabChanged && filterTimer.Enabled && displayedTab is { IsDisposed: false } previous)
        {
            filterTimer.Stop();
            _ = previous.SetFilterAsync(filter.Text);
        }
        displayedTab = tab;
        syncingControls = true;
        try
        {
            if (tabChanged || !address.Focused) address.Text = tab?.CurrentPath ?? tab?.PendingPath ?? "";
            if (tabChanged || !filter.Focused) filter.Text = tab?.Filter ?? "";
        }
        finally { syncingControls = false; }
        back.Enabled = tab?.CanGoBack == true;
        forward.Enabled = tab?.CanGoForward == true;
        up.Enabled = tab?.CurrentPath is not null;
        favorite.Text = tab?.CurrentPath is { } path && IsFavorite(path) ? "★" : "☆";
        status.Text = tab is null ? "" : tab.IsLoading ? "폴더를 여는 중..." : tab.Error is not null
            ? $"열 수 없습니다: {tab.Error}"
            : tab.SelectedCount > 0 ? $"{tab.ItemCount:N0}개 항목  ·  {tab.SelectedCount:N0}개 선택됨" : $"{tab.ItemCount:N0}개 항목";
    }

    private void RebuildNavigationTree()
    {
        navigationTree.BeginUpdate();
        try
        {
            navigationTree.Nodes.Clear();
            var quick = navigationTree.Nodes.Add("빠른 접근");
            AddLocation(quick, "홈", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            AddLocation(quick, "바탕 화면", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            AddLocation(quick, "문서", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            AddLocation(quick, "다운로드", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
            quick.Expand();
            var favorites = navigationTree.Nodes.Add("즐겨찾기");
            foreach (string path in settings.FavoriteFolders) AddLocation(favorites, LocationName(path), path, true);
            favorites.Expand();
            var drives = navigationTree.Nodes.Add("드라이브");
            try { foreach (DriveInfo drive in DriveInfo.GetDrives()) AddLocation(drives, drive.Name, drive.Name); }
            catch (IOException) { }
            drives.Expand();
        }
        finally { navigationTree.EndUpdate(); }
    }

    private static void AddLocation(TreeNode parent, string name, string path, bool favorite = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        parent.Nodes.Add(new TreeNode(name) { Tag = new NavigationLocation(path, favorite), ToolTipText = path });
    }

    private static string LocationName(string path)
    {
        try
        {
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            return string.IsNullOrEmpty(name) ? path : name;
        }
        catch (ArgumentException) { return path; }
    }

    private void NavigationTreeMouseClick(object? sender, TreeNodeMouseClickEventArgs e)
    {
        if (e.Node?.Tag is not NavigationLocation location) return;
        if (e.Button == MouseButtons.Left && CurrentTab is { } tab) _ = tab.NavigateAsync(location.Path);
        if (e.Button != MouseButtons.Right || !location.IsFavorite) return;
        var menu = new ContextMenuStrip();
        menu.Items.Add("즐겨찾기에서 제거", null, (_, _) =>
        {
            settings.FavoriteFolders.RemoveAll(path => string.Equals(path, location.Path, StringComparison.OrdinalIgnoreCase));
            RebuildNavigationTree();
            UpdateControls();
            SaveSettings();
        });
        menu.Closed += (_, _) => menu.Dispose();
        menu.Show(navigationTree, e.Location);
    }

    private bool IsFavorite(string path) => settings.FavoriteFolders.Any(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));

    private void ToggleFavorite()
    {
        if (CurrentTab?.CurrentPath is not { } path) return;
        if (IsFavorite(path)) settings.FavoriteFolders.RemoveAll(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
        else settings.FavoriteFolders.Add(path);
        RebuildNavigationTree();
        UpdateControls();
        SaveSettings();
    }

    private void ShowContextMenu(ExplorerTab tab, Point location, bool background)
    {
        if (tab.CurrentPath is null) return;
        try
        {
            if (background) ShellContextMenu.ShowBackground(this, tab.CurrentPath, location, settings.ContextMenuFavoriteIds, SaveSettings);
            else ShellContextMenu.Show(this, tab.SelectedEntries().Select(entry => entry.FullPath).ToArray(), location, settings.ContextMenuFavoriteIds, SaveSettings);
        }
        catch (Exception exception) { ShowError("메뉴를 열 수 없습니다.", exception); }
    }

    private async Task OpenSelectionAsync(ExplorerTab tab)
    {
        IReadOnlyList<FileEntry> selected = tab.SelectedEntries();
        if (selected.Count == 0) return;
        if (selected.Count == 1 && selected[0].IsDirectory) { await tab.NavigateAsync(selected[0].FullPath); return; }
        foreach (FileEntry entry in selected)
        {
            try { Process.Start(new ProcessStartInfo(entry.FullPath) { UseShellExecute = true }); }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException) { ShowError("항목을 열 수 없습니다.", exception); }
        }
    }

    private async Task GoUpAsync()
    {
        if (CurrentTab?.CurrentPath is not { } current) return;
        try
        {
            string? parent = Directory.GetParent(current)?.FullName;
            if (parent is not null) await CurrentTab.NavigateAsync(parent);
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException) { ShowError("상위 폴더로 이동할 수 없습니다.", exception); }
    }

    private Task RefreshAsync() => CurrentTab?.ReloadAsync() ?? Task.CompletedTask;

    private void CopySelection(bool cut)
    {
        string[] paths = CurrentTab?.SelectedEntries().Select(entry => entry.FullPath).ToArray() ?? [];
        if (paths.Length == 0) return;
        try
        {
            var data = new DataObject();
            var files = new StringCollection();
            files.AddRange(paths);
            data.SetFileDropList(files);
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(cut ? 2 : 1)));
            Clipboard.SetDataObject(data, true);
        }
        catch (ExternalException exception) { ShowError("클립보드에 복사할 수 없습니다.", exception); }
    }

    private void CopyPaths()
    {
        string[] paths = CurrentTab?.SelectedEntries().Select(entry => entry.FullPath).ToArray() ?? [];
        if (paths.Length == 0 && CurrentTab?.CurrentPath is { } current) paths = [current];
        if (paths.Length == 0) return;
        try { Clipboard.SetText(string.Join(Environment.NewLine, paths)); }
        catch (ExternalException exception) { ShowError("경로를 복사할 수 없습니다.", exception); }
    }

    private async Task PasteAsync()
    {
        if (CurrentTab is not { CurrentPath: { } destination } tab) return;
        try
        {
            uint clipboardVersion = GetClipboardSequenceNumber();
            IDataObject? data = Clipboard.GetDataObject();
            if (data?.GetDataPresent(DataFormats.FileDrop) != true || data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
            byte[]? effect = data.GetData("Preferred DropEffect") switch { MemoryStream stream => stream.ToArray(), byte[] bytes => bytes, _ => null };
            bool move = effect is { Length: >= 4 } && (BitConverter.ToInt32(effect, 0) & 2) != 0;
            if (await ShellFileOperations.CopyAsync(paths, destination, move, Handle))
            {
                if (move && clipboardVersion == GetClipboardSequenceNumber()) Clipboard.Clear();
                if (!tab.IsDisposed) await tab.ReloadAsync();
            }
        }
        catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException or ArgumentException)
        { ShowError("붙여넣기를 완료할 수 없습니다.", exception); }
    }

    private async Task DeleteAsync()
    {
        ExplorerTab? tab = CurrentTab;
        string[] paths = tab?.SelectedEntries().Select(entry => entry.FullPath).ToArray() ?? [];
        if (paths.Length == 0) return;
        if (MessageBox.Show(this, $"선택한 {paths.Length:N0}개 항목을 삭제하시겠습니까?", "삭제", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        try { if (await ShellFileOperations.DeleteAsync(paths, Handle) && tab is { IsDisposed: false }) await tab.ReloadAsync(); }
        catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException or ArgumentException)
        { ShowError("삭제를 완료할 수 없습니다.", exception); }
    }

    private async Task RenameAsync()
    {
        ExplorerTab? tab = CurrentTab;
        IReadOnlyList<FileEntry>? selected = tab?.SelectedEntries();
        if (selected?.Count != 1) return;
        FileEntry entry = selected[0];
        string? name = TextPrompt.Show(this, "이름 바꾸기", entry.Name);
        if (name is null || name == entry.Name) return;
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            MessageBox.Show(this, "사용할 수 없는 이름입니다.", "이름 바꾸기", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try { if (await ShellFileOperations.RenameAsync(entry.FullPath, name, Handle) && tab is { IsDisposed: false }) await tab.ReloadAsync(); }
        catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException or ArgumentException)
        { ShowError("이름을 바꿀 수 없습니다.", exception); }
    }

    private async Task CreateFolderAsync()
    {
        if (CurrentTab is not { CurrentPath: { } parent } tab) return;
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
                    if (error != 183) throw new Win32Exception(error);
                }
            });
            if (!tab.IsDisposed) await tab.ReloadAsync();
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or UnauthorizedAccessException or ArgumentException)
        { ShowError("폴더를 만들 수 없습니다.", exception); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateDirectoryW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr securityAttributes);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    private void FocusAddress() { address.Focus(); address.SelectAll(); }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.L) || keyData == (Keys.Alt | Keys.D)) { FocusAddress(); return true; }
        if (keyData == (Keys.Control | Keys.F)) { filter.Focus(); filter.SelectAll(); return true; }
        if (keyData == (Keys.Control | Keys.T)) { _ = AddTabAsync(CurrentTab?.CurrentPath); return true; }
        if (keyData == (Keys.Control | Keys.W)) { CloseCurrentTab(); return true; }
        if (keyData == (Keys.Alt | Keys.Left)) { if (CurrentTab is { } tab) _ = tab.GoBackAsync(); return true; }
        if (keyData == (Keys.Alt | Keys.Right)) { if (CurrentTab is { } tab) _ = tab.GoForwardAsync(); return true; }
        if (keyData == (Keys.Alt | Keys.Up)) { _ = GoUpAsync(); return true; }
        if (keyData == Keys.F5) { _ = RefreshAsync(); return true; }
        if (keyData == (Keys.Control | Keys.Shift | Keys.N)) { _ = CreateFolderAsync(); return true; }
        if (CurrentTab?.ContainsFocus == true)
        {
            if (keyData == (Keys.Control | Keys.C)) { CopySelection(false); return true; }
            if (keyData == (Keys.Control | Keys.X)) { CopySelection(true); return true; }
            if (keyData == (Keys.Control | Keys.V)) { _ = PasteAsync(); return true; }
            if (keyData == (Keys.Control | Keys.Shift | Keys.C)) { CopyPaths(); return true; }
            if (keyData == (Keys.Control | Keys.A)) { CurrentTab.SelectAll(); return true; }
            if (keyData == Keys.Delete) { _ = DeleteAsync(); return true; }
            if (keyData == Keys.F2) { _ = RenameAsync(); return true; }
            if (keyData == Keys.Back) { _ = GoUpAsync(); return true; }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void RestoreWindowPlacement()
    {
        if (settings.Window is not { } placement || placement.Width < 700 || placement.Height < 420) return;
        var bounds = new Rectangle(placement.X, placement.Y, placement.Width, placement.Height);
        if (!Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(bounds))) return;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        if (placement.Maximized) WindowState = FormWindowState.Maximized;
    }

    private void SaveSettings()
    {
        try { settingsStore.Save(settings); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { ShowError("설정을 저장할 수 없습니다.", exception); }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        settings.LastLocation = CurrentTab?.CurrentPath ?? settings.LastLocation;
        List<ExplorerTab> openTabs = tabs.TabPages.OfType<ExplorerTab>()
            .Where(tab => tab.CurrentPath is not null || tab.PendingPath is not null).ToList();
        settings.OpenTabs = openTabs.Select(tab => tab.CurrentPath ?? tab.PendingPath!).ToList();
        settings.ActiveTabIndex = Math.Max(0, openTabs.IndexOf(CurrentTab!));
        Rectangle bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        settings.Window = new WindowPlacement { X = bounds.X, Y = bounds.Y, Width = bounds.Width, Height = bounds.Height, Maximized = WindowState == FormWindowState.Maximized };
        SaveSettings();
        base.OnFormClosing(e);
    }

    private void ShowError(string message, Exception exception) =>
        MessageBox.Show(this, $"{message}\n\n{exception.Message}", "NKExplorer", MessageBoxButtons.OK, MessageBoxIcon.Error);

    protected override void Dispose(bool disposing)
    {
        if (disposing) { filterTimer.Dispose(); toolTip.Dispose(); }
        base.Dispose(disposing);
    }

    private sealed record NavigationLocation(string Path, bool IsFavorite);
}
