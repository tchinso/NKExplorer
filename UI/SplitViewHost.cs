using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace NKExplorer.UI;

/// <summary>
/// Builds the visual split layout for one ExplorerWorkspace. Pane views are
/// reparented into labeled hosts; the active pane receives an accent border and
/// each pane shows a trimmed path header while the workspace is split.
/// </summary>
internal sealed class SplitViewHost : UserControl, IDisposable
{
    private readonly ExplorerWorkspace workspace;
    private readonly List<PaneHost> hosts = [];
    private int builtCount = -1;
    private bool disposed;

    internal SplitViewHost(ExplorerWorkspace workspace)
    {
        this.workspace = workspace;
        workspace.Changed += OnChanged;
        Build();
    }

    private void OnChanged()
    {
        if (disposed) return;
        if (workspace.Panes.Count != builtCount) Build();
        else Refresh();
    }

    /// <summary>Updates path headers and the active highlight without recreating views.</summary>
    internal void Refresh()
    {
        if (disposed) return;
        int active = workspace.ActivePaneIndex;
        bool split = workspace.Panes.Count > 1;
        foreach (PaneHost host in hosts)
        {
            host.Container.Classes.Set("active", host.Index == active);
            host.Header.IsVisible = split;
            string path = host.Pane.CurrentPath ?? host.Pane.PendingPath ?? string.Empty;
            host.PathText.Text = path;
            ToolTip.SetTip(host.PathText, path);
            ToolTip.SetTip(host.Header, path);
        }
    }

    private void Build()
    {
        Content = null;
        hosts.Clear();
        builtCount = workspace.Panes.Count;
        int count = workspace.Panes.Count;

        // Detach previews before they are placed into new containers.
        foreach (ExplorerTab pane in workspace.Panes)
        {
            if (pane.Preview.Parent is ContentControl oldContent) oldContent.Content = null;
            else if (pane.Preview.Parent is Panel oldPanel) oldPanel.Children.Remove(pane.Preview);
        }

        var grid = new Grid();
        var columns = new ColumnDefinitions("*,5,*");
        var rows = new RowDefinitions("*,5,*");
        grid.ColumnDefinitions = count == 1 ? new ColumnDefinitions("*") : columns;
        grid.RowDefinitions = count <= 2 ? new RowDefinitions("*") : rows;

        for (int index = 0; index < count; index++)
        {
            ExplorerTab pane = workspace.Panes[index];
            (int row, int column, int rowSpan, int columnSpan) = ExplorerWorkspace.SlotOf(count, index);
            PaneHost host = CreateHost(pane, index);
            Grid.SetRow(host.Container, row);
            Grid.SetColumn(host.Container, column);
            Grid.SetRowSpan(host.Container, rowSpan);
            Grid.SetColumnSpan(host.Container, columnSpan);
            grid.Children.Add(host.Container);
            hosts.Add(host);
        }

        if (count > 1)
        {
            // Vertical splitter separating left and right columns.
            var vertical = new GridSplitter
            {
                Classes = { "splitter" },
                ResizeDirection = GridResizeDirection.Columns,
                ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                Width = 5,
                MinWidth = 5,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            Grid.SetColumn(vertical, 1);
            Grid.SetRow(vertical, 0);
            Grid.SetRowSpan(vertical, 3);
            grid.Children.Add(vertical);
        }
        if (count == 3)
        {
            var horizontal = MakeRowSplitter();
            Grid.SetColumn(horizontal, 2);
            Grid.SetRow(horizontal, 1);
            grid.Children.Add(horizontal);
        }
        else if (count == 4)
        {
            var left = MakeRowSplitter();
            Grid.SetColumn(left, 0);
            Grid.SetRow(left, 1);
            grid.Children.Add(left);
            var right = MakeRowSplitter();
            Grid.SetColumn(right, 2);
            Grid.SetRow(right, 1);
            grid.Children.Add(right);
        }

        Content = grid;
        Refresh();
    }

    private static GridSplitter MakeRowSplitter() => new()
    {
        Classes = { "splitter" },
        ResizeDirection = GridResizeDirection.Rows,
        ResizeBehavior = GridResizeBehavior.PreviousAndNext,
        Height = 5,
        MinHeight = 5,
        Width = double.NaN,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
    };

    private PaneHost CreateHost(ExplorerTab pane, int index)
    {
        var header = new Border { Classes = { "paneHeader" } };
        var pathText = new TextBlock
        {
            Classes = { "panePath" },
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        header.Child = pathText;

        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        layout.Children.Add(header);
        var content = new ContentControl
        {
            Content = pane.Preview,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        Grid.SetRow(content, 1);
        layout.Children.Add(content);

        var container = new Border
        {
            Classes = { "paneHost" },
            Child = layout,
            MinWidth = 150,
            MinHeight = 110,
            Background = Brushes.Transparent
        };
        // Tunnel so right clicks and drag presses still activate the pane.
        container.AddHandler(PointerPressedEvent, (_, _) => workspace.Select(index), RoutingStrategies.Tunnel, handledEventsToo: true);
        container.AddHandler(GotFocusEvent, (_, _) => workspace.Select(index), RoutingStrategies.Bubble, handledEventsToo: true);
        return new PaneHost(index, pane, container, header, pathText);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        workspace.Changed -= OnChanged;
        foreach (PaneHost host in hosts)
        {
            if (host.Pane.Preview.Parent is ContentControl content) content.Content = null;
        }
        Content = null;
        hosts.Clear();
    }

    private sealed record PaneHost(int Index, ExplorerTab Pane, Border Container, Border Header, TextBlock PathText);
}
