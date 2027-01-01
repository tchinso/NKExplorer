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
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NKExplorer.Configuration;
using NKExplorer.Diagnostics;
using NKExplorer.Shell;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace NKExplorer.UI;

/// <summary>
/// Presents Windows shell commands with a small, persistent favorites section.
/// Favorites are starred in the "더 보기" submenu so that the default menu stays clean.
/// Must be called on the Avalonia UI thread, which runs in an STA.
/// </summary>
internal static class ShellContextMenu
{
    private static long nextRequestId;

    public static ContextMenu? Show(Window owner, string[] paths, PixelPoint screenLocation,
        ISet<string> favoriteCommandIds, Action saveFavorites, CancellationToken cancellationToken,
        IReadOnlyList<ShellContextAppCommand>? appCommands = null,
        IList<string>? favoriteOrder = null, IDictionary<string, string>? favoriteLabels = null)
    {
        if (paths.Length == 0) return null;
        DrawingPoint location = ToDrawingPoint(screenLocation);
        IntPtr ownerHandle = owner.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        string[] selection = (string[])paths.Clone();
        long requestId = Interlocked.Increment(ref nextRequestId);
        DebugLog.Event("context-menu", $"id={requestId}; selection={string.Join(" | ", selection)}; owner=0x{ownerHandle.ToInt64():X}; screen={screenLocation}.");
        return ShowCore(owner, screenLocation, favoriteCommandIds, saveFavorites,
            new ShellMenuRequest(false, selection, ownerHandle.ToInt64(), location.X, location.Y, requestId,
                ExtendedVerbs: IsShiftPressed()), cancellationToken, requestId, appCommands,
            favoriteOrder, favoriteLabels);
    }

    public static void ShowBackground(Window owner, string directoryPath, PixelPoint screenLocation,
        ISet<string> favoriteCommandIds, Action saveFavorites, CancellationToken cancellationToken,
        IReadOnlyList<ShellContextAppCommand>? appCommands = null,
        IList<string>? favoriteOrder = null, IDictionary<string, string>? favoriteLabels = null)
    {
        DrawingPoint location = ToDrawingPoint(screenLocation);
        IntPtr ownerHandle = owner.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        long requestId = Interlocked.Increment(ref nextRequestId);
        DebugLog.Event("context-menu", $"id={requestId}; background={directoryPath}; owner=0x{ownerHandle.ToInt64():X}; screen={screenLocation}.");
        ShowCore(owner, screenLocation, favoriteCommandIds, saveFavorites,
            new ShellMenuRequest(true, [directoryPath], ownerHandle.ToInt64(), location.X, location.Y, requestId,
                ExtendedVerbs: IsShiftPressed()), cancellationToken, requestId,
            appCommands, favoriteOrder, favoriteLabels);
    }

    /// <summary>Shows app commands for cached entries which no longer have shell objects.</summary>
    public static void ShowAppOnly(Window owner, PixelPoint location, IReadOnlyList<ShellContextAppCommand> commands,
        IList<string>? favoriteOrder = null)
    {
        var menu = new ContextMenu
        {
            Placement = PlacementMode.AnchorAndGravity,
            PlacementAnchor = PopupAnchor.TopLeft,
            PlacementGravity = PopupGravity.BottomRight,
            PlacementTarget = owner
        };
        AvaloniaPoint local = owner.PointToClient(location);
        menu.PlacementRect = new Rect(local.X, local.Y, 1, 1);
        AddAppCommands(menu.Items, commands);
        if (menu.Items.Count > 0 && menu.Items[^1] is Separator) menu.Items.RemoveAt(menu.Items.Count - 1);
        OrderRootItems(menu.Items, favoriteOrder);
        if (menu.Items.Count > 0) menu.Open(owner);
    }

    internal static DrawingPoint ToDrawingPoint(PixelPoint point) => new(point.X, point.Y);

    private static bool IsShiftPressed() => (NativeShell.GetAsyncKeyState(0x10) & 0x8000) != 0;

    private static ContextMenu? ShowCore(Window owner, PixelPoint location, ISet<string> favorites,
        Action saveFavorites, ShellMenuRequest request, CancellationToken cancellationToken,
        long requestId,
        IReadOnlyList<ShellContextAppCommand>? appCommands = null,
        IList<string>? favoriteOrder = null, IDictionary<string, string>? favoriteLabels = null)
    {
        try
        {
            var presenter = new MenuPresenter(owner, request, favorites, saveFavorites, cancellationToken,
                requestId, appCommands, favoriteOrder, favoriteLabels);
            return presenter.Show(location);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or Win32Exception)
        {
            DebugLog.Exception("context-menu", $"id={requestId}; could not create menu presenter.", exception);
            Dialogs.Warn(owner, "NKExplorer", $"Windows 메뉴를 열 수 없습니다.\n{exception.Message}");
            return null;
        }
    }

    private sealed class MenuPresenter
    {
        private readonly Window owner;
        private readonly ISet<string> favorites;
        private readonly CancellationToken cancellationToken;
        private readonly long requestId;
        private readonly SynchronizationContext synchronizationContext;
        private readonly ShellMenuWorker worker;
        private readonly ShellMenuBuilder builder;
        private readonly IReadOnlyList<ShellContextAppCommand>? appCommands;
        private readonly string[] appVerbs;
        private readonly IList<string>? favoriteOrder;
        private readonly ContextMenu root = new()
        {
            Placement = PlacementMode.AnchorAndGravity,
            PlacementAnchor = PopupAnchor.TopLeft,
            PlacementGravity = PopupGravity.BottomRight
        };
        private bool closed;
        private bool disposed;
        private bool commandRequested;

        internal MenuPresenter(Window owner, ShellMenuRequest request,
            ISet<string> favorites, Action saveFavorites, CancellationToken cancellationToken,
            long requestId,
            IReadOnlyList<ShellContextAppCommand>? appCommands = null,
            IList<string>? favoriteOrder = null, IDictionary<string, string>? favoriteLabels = null)
        {
            this.owner = owner;
            this.favorites = favorites;
            this.cancellationToken = cancellationToken;
            this.requestId = requestId;
            this.appCommands = appCommands;
            appVerbs = appCommands?.Where(command => command.ShellVerb is not null)
                .Select(command => command.ShellVerb!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
            this.favoriteOrder = favoriteOrder;
            synchronizationContext = SynchronizationContext.Current ?? new DispatcherSynchronizationContext();
            worker = new ShellMenuWorker(synchronizationContext, request, PopulateMenu, ShowError, InvokeAppCommand);
            builder = new ShellMenuBuilder(favorites, saveFavorites,
                InvokeShellCommand,
                () =>
                {
                    DrawingPoint position = CursorScreenPosition();
                    bool? pasteAvailable = appCommands?.FirstOrDefault(command => command.ShellVerb == "paste")?.IsEnabled;
                    commandRequested = true;
                    worker.ShowOriginal(position, pasteAvailable, appVerbs, cancellationToken);
                },
                exception => Dialogs.Warn(owner, "NKExplorer", $"즐겨찾기를 저장할 수 없습니다.\n{exception.Message}"),
                favoriteOrder, favoriteLabels,
                appCommands?.FirstOrDefault(command => command.ShellVerb == "paste")?.IsEnabled);
            root.Closed += (_, _) =>
            {
                DebugLog.Event("context-menu", $"id={requestId}; popup closed.");
                closed = true;
                // The popup closes before a clicked command is posted. Defer
                // shutdown so the command is posted to the shell STA first.
                synchronizationContext.Post(_ => DisposeWhenIdle(), null);
            };
        }

        internal ContextMenu Show(PixelPoint location)
        {
            DebugLog.Event("context-menu", $"id={requestId}; creating popup.");
            FillLoading(root.Items, appCommands, favoriteOrder);
            Position(root, location);
            root.Open(owner);
            DebugLog.Event("context-menu", $"id={requestId}; popup opened; starting shell worker.");
            worker.Start();
            return root;
        }

        private void Position(ContextMenu menu, PixelPoint screenLocation)
        {
            menu.PlacementTarget = owner;
            AvaloniaPoint local = owner.PointToClient(screenLocation);
            menu.PlacementRect = new Rect(local.X, local.Y, 1, 1);
        }

        private void PopulateMenu(IReadOnlyList<ShellMenuEntry> entries, bool limited)
        {
            if (closed) return;
            DebugLog.Event("context-menu", $"id={requestId}; populating {entries.Count} shell entries.");
            FillLoaded(root.Items, appCommands, builder.Build(entries), favoriteOrder);
            if (limited)
                root.Items.Add(new MenuItem { Header = "일부 Windows 메뉴를 불러오지 못했습니다.", IsEnabled = false });
            DebugLog.Event("context-menu", $"id={requestId}; menu populated.");
        }

        private void InvokeShellCommand(uint command)
        {
            DebugLog.Event("context-menu", $"id={requestId}; invoking command.");
            commandRequested = true;
            worker.Invoke(command, appVerbs);
        }

        private void InvokeAppCommand(string verb)
        {
            ShellContextAppCommand? app = appCommands?.FirstOrDefault(item =>
                item.ShellVerb is not null && string.Equals(item.ShellVerb, verb, StringComparison.OrdinalIgnoreCase));
            if (app?.IsEnabled == true) app.Invoke();
        }

        private void ShowError(Exception exception)
        {
            DebugLog.Exception("context-menu", $"id={requestId}; shell menu failed.", exception);
            if (closed)
            {
                if (commandRequested)
                    Dialogs.Warn(owner, "NKExplorer", $"명령을 실행할 수 없습니다.\n{exception.Message}");
                return;
            }
            FillError(root.Items, appCommands, exception, error => Dialogs.Warn(owner, "NKExplorer", error.Message), favoriteOrder);
        }

        private void DisposeWhenIdle()
        {
            if (disposed || !closed) return;
            disposed = true;
            DebugLog.Event("context-menu", $"id={requestId}; stopping shell worker.");
            worker.Stop();
            root.Items.Clear();
        }
    }

    internal static DrawingPoint CursorScreenPosition()
    {
        return GetCursorPos(out var point) ? new DrawingPoint(point.X, point.Y) : new DrawingPoint(0, 0);
    }

    /// <summary>Adds the app-owned commands and, at the root, one trailing separator.</summary>
    internal static void AddAppCommands(ItemCollection target, IReadOnlyList<ShellContextAppCommand>? commands,
        bool trailingSeparator = true)
    {
        if (commands is not { Count: > 0 }) return;
        bool added = false;
        foreach (ShellContextAppCommand command in commands)
        {
            if (!command.Visible) continue;
            if (command.Children is { Count: > 0 })
            {
                ShellContextAppCommand[] visibleChildren = command.Children.Where(child => child.Visible).ToArray();
                if (visibleChildren.Length == 0) continue;
                var submenu = new MenuItem
                {
                    Header = command.Header,
                    IsEnabled = command.IsEnabled,
                    Tag = command.Tag ?? ContextMenuFavorites.IdForLabel(command.Header)
                };
                AddAppCommands(submenu.Items, visibleChildren, trailingSeparator: false);
                target.Add(submenu);
                added = true;
                continue;
            }
            Action invoke = command.Invoke;
            var item = new MenuItem
            {
                Header = command.Header, IsEnabled = command.IsEnabled,
                Tag = command.Tag ?? ContextMenuFavorites.IdForLabel(command.Header)
            };
            item.Click += (_, _) => invoke();
            target.Add(item);
            added = true;
        }
        if (trailingSeparator && added) target.Add(new Separator());
    }

    /// <summary>Root items while the shell menu is loading; app commands stay at the top.</summary>
    internal static void FillLoading(ItemCollection target, IReadOnlyList<ShellContextAppCommand>? commands,
        IList<string>? favoriteOrder = null)
    {
        target.Clear();
        AddAppCommands(target, commands);
        target.Add(new MenuItem { Header = "메뉴 불러오는 중…", IsEnabled = false });
        OrderRootItems(target, favoriteOrder);
    }

    /// <summary>Root items after the shell menu loaded, preserving app commands at the top.</summary>
    internal static void FillLoaded(ItemCollection target, IReadOnlyList<ShellContextAppCommand>? commands,
        IReadOnlyList<MenuItem> shellItems, IList<string>? favoriteOrder = null)
    {
        target.Clear();
        AddAppCommands(target, commands);
        foreach (MenuItem item in shellItems) target.Add(item);
        OrderRootItems(target, favoriteOrder);
    }

    /// <summary>Root items when the shell menu failed; app commands remain usable above the error.</summary>
    internal static void FillError(ItemCollection target, IReadOnlyList<ShellContextAppCommand>? commands,
        Exception exception, Action<Exception> showDetails, IList<string>? favoriteOrder = null)
    {
        target.Clear();
        AddAppCommands(target, commands);
        var error = new MenuItem { Header = "Windows 메뉴를 불러오지 못했습니다. 자세히 보기" };
        error.Click += (_, _) => showDetails(exception);
        target.Add(error);
        OrderRootItems(target, favoriteOrder);
    }

    private static void OrderRootItems(ItemCollection target, IList<string>? favoriteOrder)
    {
        if (favoriteOrder is null) return;
        MenuItem[] items = target.OfType<MenuItem>().ToArray();
        var visibleFavorites = items.Select(item => item.Tag as string)
            .Where(id => id is not null && !ContextMenuFavorites.IsBuiltInId(id))
            .Select(id => id!);
        var order = ContextMenuFavorites.CompleteOrder(favoriteOrder, visibleFavorites)
            .Select((id, index) => (id, index))
            .ToDictionary(item => item.id, item => item.index, StringComparer.OrdinalIgnoreCase);
        var sorted = items.Select((item, index) => (item, index))
            .OrderBy(pair => pair.item.Tag is string id ? order.GetValueOrDefault(id, int.MaxValue) : int.MaxValue)
            .ThenBy(pair => pair.index).Select(pair => pair.item).ToArray();
        target.Clear();
        foreach (MenuItem item in sorted) target.Add(item);
    }

    /// <summary>Builds the visible menu tree from shell entries, independently of the shell worker.</summary>
    internal sealed class ShellMenuBuilder
    {
        private readonly ISet<string> favorites;
        private readonly Action saveFavorites;
        private readonly Action<uint> invokeCommand;
        private readonly Action showOriginal;
        private readonly Action<Exception>? saveFailed;
        private readonly IList<string>? favoriteOrder;
        private readonly IDictionary<string, string>? favoriteLabels;
        private readonly bool? appPasteAvailable;
        private readonly Dictionary<string, List<FavoriteMenuItem>> starredItems = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> currentLabels = new(StringComparer.OrdinalIgnoreCase);

        internal ShellMenuBuilder(ISet<string> favorites, Action saveFavorites, Action<uint> invokeCommand,
            Action showOriginal, Action<Exception>? saveFailed = null,
            IList<string>? favoriteOrder = null, IDictionary<string, string>? favoriteLabels = null,
            bool? appPasteAvailable = null)
        {
            this.favorites = favorites;
            this.saveFavorites = saveFavorites;
            this.invokeCommand = invokeCommand;
            this.showOriginal = showOriginal;
            this.saveFailed = saveFailed;
            this.favoriteOrder = favoriteOrder;
            this.favoriteLabels = favoriteLabels;
            this.appPasteAvailable = appPasteAvailable;
        }

        internal List<MenuItem> Build(IReadOnlyList<ShellMenuEntry> entries)
        {
            starredItems.Clear();
            currentLabels.Clear();
            var result = new List<MenuItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<ShellMenuEntry> found = EnumerateFavorites(entries, seen).ToList();
            var order = (favoriteOrder ?? Array.Empty<string>())
                .Select((key, index) => (key, index))
                .GroupBy(item => item.key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().index, StringComparer.OrdinalIgnoreCase);
            foreach (ShellMenuEntry favorite in found.OrderBy(entry => order.GetValueOrDefault(entry.Key, int.MaxValue)))
            {
                MenuItem? item = CreateItem(favorite, showFavoriteStars: false);
                if (item is not null)
                {
                    item.Tag = favorite.Key;
                    result.Add(item);
                }
            }

            var more = new MenuItem { Header = "더 보기", Tag = "app:more" };
            AddEntries(more.Items, entries, showFavoriteStars: true);
            if (more.Items.Count > 0) result.Add(more);
            var original = new MenuItem { Header = "Windows 원본 메뉴", Tag = "app:original" };
            original.Click += (_, _) => showOriginal();
            result.Add(original);
            return result;
        }

        private IEnumerable<ShellMenuEntry> EnumerateFavorites(IEnumerable<ShellMenuEntry> entries,
            HashSet<string> seen)
        {
            foreach (ShellMenuEntry entry in entries)
            {
                if (entry.IsSeparator) continue;
                if (favorites.Contains(entry.Key) && !ContextMenuFavorites.IsBuiltIn(entry.Key) && seen.Add(entry.Key)) yield return entry;
                foreach (ShellMenuEntry child in EnumerateFavorites(entry.Children, seen)) yield return child;
            }
        }

        private void AddEntries(ItemCollection target, IEnumerable<ShellMenuEntry> entries, bool showFavoriteStars)
        {
            bool pendingSeparator = false;
            foreach (ShellMenuEntry entry in entries)
            {
                if (entry.IsSeparator)
                {
                    pendingSeparator = target.Count > 0;
                    continue;
                }
                MenuItem? item = CreateItem(entry, showFavoriteStars);
                if (item is null) continue;
                if (pendingSeparator) target.Add(new Separator());
                pendingSeparator = false;
                target.Add(item);
            }
        }

        private MenuItem? CreateItem(ShellMenuEntry entry, bool showFavoriteStars)
        {
            // A disabled Shell paste entry would otherwise remain in "더 보기"
            // even when the app's own paste command is hidden.
            if (entry.IsPaste && (!entry.Enabled || appPasteAvailable == false)) return null;
            currentLabels.TryAdd(entry.Key, entry.Text);
            if (favoriteLabels is not null && favorites.Contains(entry.Key) && !ContextMenuFavorites.IsBuiltIn(entry.Key))
                favoriteLabels[entry.Key] = entry.Text;
            showFavoriteStars &= !ContextMenuFavorites.IsBuiltIn(entry.Key);
            bool starred = favorites.Contains(entry.Key);
            var item = new FavoriteMenuItem(entry.Text.Replace("_", "__", StringComparison.Ordinal),
                showStar: showFavoriteStars, starred: starred, shellEnabled: entry.Enabled,
                onStarClick: showFavoriteStars ? () => ToggleFavorite(entry.Key) : null)
            {
                ToggleType = MenuItemToggleType.None,
                IsChecked = entry.Checked
            };
            if (showFavoriteStars)
            {
                if (!starredItems.TryGetValue(entry.Key, out List<FavoriteMenuItem>? sameKey))
                    starredItems[entry.Key] = sameKey = [];
                sameKey.Add(item);
            }
            AddEntries(item.Items, entry.Children, showFavoriteStars);
            if (item.Items.Count == 0 && entry.Command is uint command)
            {
                if (entry.Enabled) item.Click += (_, _) => invokeCommand(command);
            }
            else if (item.Items.Count == 0 && entry.Command is null)
                return null;
            return item;
        }

        /// <summary>Toggles one command key and synchronizes every visible star for that key.</summary>
        internal void ToggleFavorite(string key)
        {
            if (ContextMenuFavorites.IsBuiltIn(key)) return;
            bool starred;
            if (favorites.Contains(key))
            {
                favorites.Remove(key);
                if (favoriteOrder is not null)
                {
                    for (int index = favoriteOrder.Count - 1; index >= 0; index--)
                        if (string.Equals(favoriteOrder[index], key, StringComparison.OrdinalIgnoreCase)) favoriteOrder.RemoveAt(index);
                }
                favoriteLabels?.Remove(key);
                starred = false;
            }
            else
            {
                favorites.Add(key);
                if (favoriteOrder is not null && !favoriteOrder.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    int index = -1;
                    for (int i = 0; i < favoriteOrder.Count; i++)
                        if (favoriteOrder[i].Equals("app:more", StringComparison.OrdinalIgnoreCase) ||
                            favoriteOrder[i].Equals("app:original", StringComparison.OrdinalIgnoreCase)) { index = i; break; }
                    if (index < 0) favoriteOrder.Add(key);
                    else favoriteOrder.Insert(index, key);
                }
                if (favoriteLabels is not null && currentLabels.TryGetValue(key, out string? label)) favoriteLabels[key] = label;
                starred = true;
            }
            if (starredItems.TryGetValue(key, out List<FavoriteMenuItem>? items))
                foreach (FavoriteMenuItem item in items) item.SetStarred(starred);
            try
            {
                saveFavorites();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                System.Security.SecurityException)
            {
                saveFailed?.Invoke(exception);
            }
        }
    }

    /// <summary>A menu item that optionally carries a favorite star in its icon column.</summary>
    internal sealed class FavoriteMenuItem : MenuItem
    {
        private const string StarGeometry =
            "M12 3.2l2.7 5.7 6.2.8-4.6 4.3 1.2 6.1L12 17.2l-5.5 2.9 1.2-6.1L3.1 9.7l6.2-.8Z";
        private readonly Border? starHost;
        private readonly Action? starClicked;
        private IPointer? pressedPointer;
        private bool pressedOnStar;

        internal FavoriteMenuItem(string header, bool showStar = false, bool starred = false,
            Action? onStarClick = null, bool shellEnabled = true)
        {
            Header = header;
            ShellEnabled = shellEnabled;
            starClicked = onStarClick;
            if (!showStar) return;

            starHost = new Border
            {
                Classes = { "menuStar" },
                Width = 22,
                Height = 22,
                Background = Avalonia.Media.Brushes.Transparent,
                Child = new ShapePath
                {
                    Data = Geometry.Parse(StarGeometry),
                    Width = 14,
                    Height = 14,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                }
            };
            Icon = starHost;
            SetStarred(starred);
            // Tunneling observes the star before MenuItem's own click, submenu and
            // dismissal handling, so a star press never runs or opens the command.
            AddHandler(PointerPressedEvent, OnStarPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            AddHandler(PointerReleasedEvent, OnStarPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
            AddHandler(PointerCaptureLostEvent, OnStarPointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
        }

        /// <summary>Whether the underlying shell command is enabled; the item itself stays interactive for its star.</summary>
        internal bool ShellEnabled { get; }

        internal bool HasStar => starHost is not null;

        internal bool IsStarred { get; private set; }

        // A derived control is styled by its own type unless it opts into the base
        // key. Without this the Fluent theme supplies no template and the item
        // renders as an empty line.
        protected override Type StyleKeyOverride => typeof(MenuItem);

        internal void SetStarred(bool starred)
        {
            if (starHost is null) return;
            IsStarred = starred;
            starHost.Classes.Set("starred", starred);
            AutomationPropertiesSetName(starHost, starred ? "즐겨찾기에서 제거" : "즐겨찾기에 추가");
        }

        private static void AutomationPropertiesSetName(Control control, string name) =>
            Avalonia.Automation.AutomationProperties.SetName(control, name);

        private bool IsInStar(object? source)
        {
            if (starHost is null || source is not Visual visual) return false;
            for (Visual? current = visual; current is not null; current = current.GetVisualParent())
            {
                if (ReferenceEquals(current, starHost)) return true;
                if (ReferenceEquals(current, this)) return false;
            }
            return false;
        }

        private void OnStarPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (starHost is null || !IsInStar(e.Source)) return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            pressedOnStar = true;
            pressedPointer = e.Pointer;
            e.Handled = true;
        }

        private void OnStarPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (!pressedOnStar || starHost is null) return;
            if (!ReferenceEquals(e.Pointer, pressedPointer) || e.InitialPressMouseButton != MouseButton.Left) return;
            pressedOnStar = false;
            pressedPointer = null;
            e.Handled = true;
            AvaloniaPoint position = e.GetPosition(starHost);
            bool inside = IsInStar(e.Source) ||
                (position.X >= 0 && position.Y >= 0 && position.X <= starHost.Bounds.Width && position.Y <= starHost.Bounds.Height);
            if (inside) starClicked?.Invoke();
        }

        private void OnStarPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            if (!pressedOnStar || !ReferenceEquals(e.Pointer, pressedPointer)) return;
            pressedOnStar = false;
            pressedPointer = null;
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

/// <summary>An app-owned command shown at the top of the shell context menu.</summary>
internal sealed record ShellContextAppCommand(string Header, Action Invoke,
    bool IsEnabled = true, string? ShellVerb = null, bool Visible = true,
    string? Tag = null, IReadOnlyList<ShellContextAppCommand>? Children = null)
{
    /// <summary>Retains the command for shell routing while hiding it when unavailable.</summary>
    internal static ShellContextAppCommand WhenAvailable(string header, Action invoke, bool available, string? shellVerb = null) =>
        new(header, invoke, available, shellVerb, available);

    /// <summary>Creates a submenu whose parent item only opens the child commands.</summary>
    internal static ShellContextAppCommand Submenu(string header, IReadOnlyList<ShellContextAppCommand> children,
        string? tag = null) => new(header, static () => { }, Tag: tag, Children: children);
}
