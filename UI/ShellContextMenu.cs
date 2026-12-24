using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using Avalonia;
using AvaloniaPoint = Avalonia.Point;
using DrawingPoint = System.Drawing.Point;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NKExplorer.Shell;

namespace NKExplorer.UI;

/// <summary>
/// Presents Windows shell commands with a small, persistent favorites section.
/// Must be called on the Avalonia UI thread, which runs in an STA.
/// </summary>
internal static class ShellContextMenu
{
    public static void Show(Window owner, string[] paths, PixelPoint screenLocation,
        ISet<string> favoriteCommandIds, Action saveFavorites, CancellationToken cancellationToken)
    {
        if (paths.Length == 0) return;
        DrawingPoint location = ToDrawingPoint(screenLocation);
        IntPtr ownerHandle = owner.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        string[] selection = (string[])paths.Clone();
        ShowCore(owner, screenLocation, favoriteCommandIds, saveFavorites,
            () => ShellMenuSession.ForSelection(ownerHandle, selection, location), cancellationToken);
    }

    public static void ShowBackground(Window owner, string directoryPath, PixelPoint screenLocation,
        ISet<string> favoriteCommandIds, Action saveFavorites, CancellationToken cancellationToken)
    {
        DrawingPoint location = ToDrawingPoint(screenLocation);
        IntPtr ownerHandle = owner.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        ShowCore(owner, screenLocation, favoriteCommandIds, saveFavorites,
            () => ShellMenuSession.ForBackground(ownerHandle, directoryPath, location), cancellationToken);
    }

    internal static DrawingPoint ToDrawingPoint(PixelPoint point) => new(point.X, point.Y);

    private static void ShowCore(Window owner, PixelPoint location, ISet<string> favorites,
        Action saveFavorites, Func<ShellMenuSession> createSession, CancellationToken cancellationToken)
    {
        try
        {
            var presenter = new MenuPresenter(owner, createSession, favorites, saveFavorites, cancellationToken);
            presenter.Show(location);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or Win32Exception)
        {
            Dialogs.Warn(owner, "NKExplorer", $"Windows 메뉴를 열 수 없습니다.\n{exception.Message}");
        }
    }

    private sealed class MenuPresenter
    {
        private readonly Window owner;
        private readonly ISet<string> favorites;
        private readonly Action saveFavorites;
        private readonly CancellationToken cancellationToken;
        private readonly SynchronizationContext synchronizationContext;
        private readonly ShellMenuWorker worker;
        private readonly ContextMenu root = new()
        {
            Placement = PlacementMode.AnchorAndGravity,
            PlacementAnchor = PopupAnchor.TopLeft,
            PlacementGravity = PopupGravity.BottomRight
        };
        private bool closed;
        private bool disposed;
        private bool commandRequested;

        internal MenuPresenter(Window owner, Func<ShellMenuSession> createSession,
            ISet<string> favorites, Action saveFavorites, CancellationToken cancellationToken)
        {
            this.owner = owner;
            this.favorites = favorites;
            this.saveFavorites = saveFavorites;
            this.cancellationToken = cancellationToken;
            synchronizationContext = SynchronizationContext.Current ?? new DispatcherSynchronizationContext();
            worker = new ShellMenuWorker(synchronizationContext, createSession, PopulateMenu, ShowError);
            root.Closed += (_, _) =>
            {
                closed = true;
                // The popup closes before a clicked command is posted. Defer
                // shutdown so the command is posted to the shell STA first.
                synchronizationContext.Post(_ => DisposeWhenIdle(), null);
            };
        }

        internal void Show(PixelPoint location)
        {
            root.Items.Add(new MenuItem { Header = "메뉴 불러오는 중…", IsEnabled = false });
            Position(root, location);
            root.Open(owner);
            worker.Start();
        }

        private void Position(ContextMenu menu, PixelPoint screenLocation)
        {
            menu.PlacementTarget = owner;
            AvaloniaPoint local = owner.PointToClient(screenLocation);
            menu.PlacementRect = new Rect(local.X, local.Y, 1, 1);
        }

        private void PopulateMenu(IReadOnlyList<ShellMenuEntry> entries)
        {
            if (closed) return;
            root.Items.Clear();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ShellMenuEntry favorite in EnumerateFavorites(entries, seen))
            {
                MenuItem? item = CreateItem(favorite, false);
                if (item is not null) root.Items.Add(item);
            }

            var more = new MenuItem { Header = "더 보기" };
            AddEntries(more.Items, entries, true);
            if (more.Items.Count > 0) more.Items.Add(new Separator());
            var original = new MenuItem { Header = "Windows 원본 메뉴" };
            original.Click += (_, _) =>
            {
                DrawingPoint position = CursorScreenPosition();
                Invoke(session => session.ShowOriginal(position, cancellationToken));
            };
            more.Items.Add(original);
            root.Items.Add(more);
        }

        private static DrawingPoint CursorScreenPosition()
        {
            return GetCursorPos(out var point) ? new DrawingPoint(point.X, point.Y) : new DrawingPoint(0, 0);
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

        private void AddEntries(ItemCollection target, IEnumerable<ShellMenuEntry> entries,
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
                MenuItem? item = CreateItem(entry, excludeFavorites);
                if (item is null) continue;
                if (pendingSeparator) target.Add(new Separator());
                pendingSeparator = false;
                target.Add(item);
            }
        }

        private MenuItem? CreateItem(ShellMenuEntry entry, bool excludeFavorites)
        {
            var item = new FavoriteMenuItem(entry.Text.Replace("_", "__", StringComparison.Ordinal),
                () => ShowFavoriteAction(entry.Key))
            {
                IsEnabled = entry.Enabled,
                ToggleType = MenuItemToggleType.None,
                IsChecked = entry.Checked
            };
            ToolTip.SetTip(item, "항목을 마우스 오른쪽 버튼으로 클릭하여 즐겨찾기를 설정합니다.");
            AddEntries(item.Items, entry.Children, excludeFavorites);
            if (item.Items.Count == 0 && entry.Command is uint command)
                item.Click += (_, _) => Invoke(session => session.Invoke(command));
            else if (item.Items.Count == 0 && entry.Command is null)
                return null;
            return item;
        }

        private void ShowFavoriteAction(string key)
        {
            DrawingPoint position = CursorScreenPosition();
            root.Close();
            var popup = new ContextMenu
            {
                Placement = PlacementMode.AnchorAndGravity,
                PlacementAnchor = PopupAnchor.TopLeft,
                PlacementGravity = PopupGravity.BottomRight
            };
            var toggle = new MenuItem { Header = favorites.Contains(key) ? "즐겨찾기에서 제거" : "즐겨찾기에 추가" };
            toggle.Click += (_, _) =>
            {
                try
                {
                    if (!favorites.Remove(key)) favorites.Add(key);
                    saveFavorites();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Dialogs.Warn(owner, "NKExplorer", $"즐겨찾기를 저장할 수 없습니다.\n{exception.Message}");
                }
            };
            popup.Items.Add(toggle);
            popup.Closed += (_, _) => popup.Items.Clear();
            Position(popup, new PixelPoint(position.X, position.Y));
            popup.Open(owner);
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
                if (commandRequested)
                    Dialogs.Warn(owner, "NKExplorer", $"명령을 실행할 수 없습니다.\n{exception.Message}");
                return;
            }
            root.Items.Clear();
            var error = new MenuItem { Header = "Windows 메뉴를 불러오지 못했습니다. 자세히 보기" };
            error.Click += (_, _) => Dialogs.Warn(owner, "NKExplorer", exception.Message);
            root.Items.Add(error);
        }

        private void DisposeWhenIdle()
        {
            if (disposed || !closed) return;
            disposed = true;
            worker.Stop();
            root.Items.Clear();
        }
    }

    /// <summary>A menu item whose right click opens the favorites action instead of running the command.</summary>
    internal sealed class FavoriteMenuItem : MenuItem
    {
        private readonly Action rightClick;

        internal FavoriteMenuItem(string header, Action rightClick)
        {
            this.rightClick = rightClick;
            Header = header;
        }

        // A derived control is styled by its own type unless it opts into the base
        // key. Without this the Fluent theme supplies no template and the item
        // renders as an empty line.
        protected override Type StyleKeyOverride => typeof(MenuItem);

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
            {
                e.Handled = true;
                return;
            }
            base.OnPointerPressed(e);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            if (e.InitialPressMouseButton == MouseButton.Right)
            {
                e.Handled = true;
                rightClick();
                return;
            }
            base.OnPointerReleased(e);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);
}

/// <summary>Adapts the Avalonia dispatcher to the shell worker's synchronization context.</summary>
internal sealed class DispatcherSynchronizationContext : SynchronizationContext
{
    public override void Post(SendOrPostCallback callback, object? state) =>
        Dispatcher.UIThread.Post(() => callback(state));
}
