namespace NKExplorer.Shell;

/// <summary>
/// Presents Windows shell commands with a small, persistent favorites section.
/// Call from the WinForms UI thread, which must run in an STA.
/// </summary>
public static class ShellContextMenu
{
    public static void Show(IWin32Window owner, string[] paths, Point screenLocation,
        ISet<string> favoriteCommandIds, Action saveFavorites)
    {
        if (paths.Length == 0) return;
        IntPtr ownerHandle = owner.Handle;
        string[] selection = (string[])paths.Clone();
        ShowCore(owner, screenLocation, favoriteCommandIds, saveFavorites,
            () => ShellMenuSession.ForSelection(ownerHandle, selection, screenLocation));
    }

    public static void ShowBackground(IWin32Window owner, string directoryPath, Point screenLocation,
        ISet<string> favoriteCommandIds, Action saveFavorites)
    {
        IntPtr ownerHandle = owner.Handle;
        ShowCore(owner, screenLocation, favoriteCommandIds, saveFavorites,
            () => ShellMenuSession.ForBackground(ownerHandle, directoryPath, screenLocation));
    }

    private static void ShowCore(IWin32Window owner, Point location, ISet<string> favorites,
        Action saveFavorites, Func<ShellMenuSession> createSession)
    {
        try
        {
            var presenter = new MenuPresenter(owner, createSession, favorites, saveFavorites);
            presenter.Show(location);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(owner, $"Windows 메뉴를 열 수 없습니다.\n{exception.Message}",
                "NKExplorer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private sealed class MenuPresenter
    {
        private readonly IWin32Window owner;
        private readonly ISet<string> favorites;
        private readonly Action saveFavorites;
        private readonly Action<ContextMenuStrip, Point> showFavoritePopup;
        // Unlike ContextMenuStrip, a plain drop-down does not treat right clicks
        // as command activation, so they can safely open the favorites action.
        private readonly ToolStripDropDownMenu root = new() { ShowImageMargin = false };
        private readonly SynchronizationContext synchronizationContext;
        private readonly ShellMenuWorker worker;
        private bool closed;
        private bool disposed;
        private bool commandRequested;

        internal MenuPresenter(IWin32Window owner, Func<ShellMenuSession> createSession,
            ISet<string> favorites, Action saveFavorites,
            Action<ContextMenuStrip, Point>? showFavoritePopup = null)
        {
            this.owner = owner;
            this.favorites = favorites;
            this.saveFavorites = saveFavorites;
            this.showFavoritePopup = showFavoritePopup ?? ((popup, point) => popup.Show(point));
            synchronizationContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            worker = new ShellMenuWorker(synchronizationContext, createSession, PopulateMenu, ShowError);
        }

        internal void Show(Point location)
        {
            root.Items.Add(new ToolStripMenuItem("메뉴 불러오는 중…") { Enabled = false });
            root.Closed += (_, _) =>
            {
                closed = true;
                // ToolStrip closes before raising Click. Defer shutdown so the
                // command is posted to the shell STA before its exit request.
                synchronizationContext.Post(_ => DisposeWhenIdle(), null);
            };
            root.Show(location);
            worker.Start();
        }

        private void PopulateMenu(IReadOnlyList<ShellMenuEntry> entries)
        {
            if (closed) return;
            root.SuspendLayout();
            root.Items.Clear();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ShellMenuEntry favorite in EnumerateFavorites(entries, seen))
            {
                ToolStripMenuItem? item = CreateItem(favorite, false);
                if (item is not null) root.Items.Add(item);
            }

            var more = new ToolStripMenuItem("더 보기");
            AddEntries(more.DropDownItems, entries, true);
            if (more.DropDownItems.Count > 0) more.DropDownItems.Add(new ToolStripSeparator());
            var original = new ToolStripMenuItem("Windows 원본 메뉴");
            original.Click += (_, _) =>
            {
                Point position = Cursor.Position;
                Invoke(session => session.ShowOriginal(position));
            };
            more.DropDownItems.Add(original);
            root.Items.Add(more);
            root.ResumeLayout(true);
        }

        private IEnumerable<ShellMenuEntry> EnumerateFavorites(IEnumerable<ShellMenuEntry> entries,
            HashSet<string> seen)
        {
            foreach (ShellMenuEntry entry in entries)
            {
                if (entry.IsSeparator) continue;
                if (favorites.Contains(entry.Key) && seen.Add(entry.Key)) yield return entry;
                foreach (ShellMenuEntry child in EnumerateFavorites(entry.Children, seen)) yield return child;
            }
        }

        private void AddEntries(ToolStripItemCollection target, IEnumerable<ShellMenuEntry> entries,
            bool excludeFavorites)
        {
            bool pendingSeparator = false;
            foreach (ShellMenuEntry entry in entries)
            {
                if (entry.IsSeparator)
                {
                    pendingSeparator = target.Count > 0;
                    continue;
                }
                if (excludeFavorites && favorites.Contains(entry.Key)) continue;
                ToolStripMenuItem? item = CreateItem(entry, excludeFavorites);
                if (item is null) continue;
                if (pendingSeparator) target.Add(new ToolStripSeparator());
                pendingSeparator = false;
                target.Add(item);
            }
        }

        private ToolStripMenuItem? CreateItem(ShellMenuEntry entry, bool excludeFavorites)
        {
            var item = new FavoriteAwareMenuItem(entry.Text.Replace("&", "&&", StringComparison.Ordinal),
                () => ShowFavoriteAction(entry.Key))
            {
                Enabled = entry.Enabled,
                Checked = entry.Checked,
                ToolTipText = "항목을 마우스 오른쪽 버튼으로 클릭하여 즐겨찾기를 설정합니다."
            };
            AddEntries(item.DropDownItems, entry.Children, excludeFavorites);
            if (item.DropDownItems.Count == 0 && entry.Command is uint command)
                item.Click += (_, _) => Invoke(session => session.Invoke(command));
            else if (item.DropDownItems.Count == 0 && entry.Command is null)
            {
                item.Dispose();
                return null;
            }
            return item;
        }

        private void ShowFavoriteAction(string key)
        {
            Point position = Cursor.Position;
            root.Close();
            var popup = new ContextMenuStrip { ShowImageMargin = false };
            var toggle = new ToolStripMenuItem(favorites.Contains(key)
                ? "즐겨찾기에서 제거" : "즐겨찾기에 추가");
            toggle.Click += (_, _) =>
            {
                try
                {
                    if (!favorites.Remove(key)) favorites.Add(key);
                    saveFavorites();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    MessageBox.Show(owner, $"즐겨찾기를 저장할 수 없습니다.\n{exception.Message}",
                        "NKExplorer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            popup.Items.Add(toggle);
            popup.Closed += (_, _) => popup.Dispose();
            showFavoritePopup(popup, position);
        }

        private void Invoke(Action<ShellMenuSession> action)
        {
            commandRequested = true;
            worker.Invoke(action);
        }

        private void ShowError(Exception exception)
        {
            if (closed)
            {
                if (commandRequested && owner is not Control { IsDisposed: true })
                    MessageBox.Show(owner, $"명령을 실행할 수 없습니다.\n{exception.Message}",
                        "NKExplorer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            root.Items.Clear();
            var error = new ToolStripMenuItem("Windows 메뉴를 불러오지 못했습니다. 자세히 보기");
            error.Click += (_, _) => MessageBox.Show(owner, exception.Message, "NKExplorer",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            root.Items.Add(error);
        }

        private void DisposeWhenIdle()
        {
            if (disposed || !closed) return;
            disposed = true;
            worker.Stop();
            root.Dispose();
        }
    }

    private sealed class FavoriteAwareMenuItem : ToolStripMenuItem
    {
        private readonly Action rightClick;

        internal FavoriteAwareMenuItem(string text, Action rightClick) : base(text)
        {
            this.rightClick = rightClick;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) rightClick();
            else base.OnMouseUp(e);
        }
    }
}
