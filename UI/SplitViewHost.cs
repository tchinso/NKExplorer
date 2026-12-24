using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace NKExplorer.UI;

/// <summary>
/// Builds the vertical split layout for one ExplorerWorkspace. Every pane is a
/// full-height column; the active pane receives an accent border and each pane
/// shows a trimmed path header while the workspace is split.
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
        grid.ColumnDefinitions = new ColumnDefinitions(count == 1 ? "*" : "*," + string.Join(",", Enumerable.Range(1, count - 1).Select(_ => "5,*")));
        grid.RowDefinitions = new RowDefinitions("*");

        for (int index = 0; index < count; index++)
        {
            ExplorerTab pane = workspace.Panes[index];
            PaneHost host = CreateHost(pane, index);
            Grid.SetRow(host.Container, 0);
            Grid.SetColumn(host.Container, index * 2);
            grid.Children.Add(host.Container);
            hosts.Add(host);
        }

        // One vertical splitter for each boundary between two columns.
        for (int index = 1; index < count; index++)
        {
            var vertical = new GridSplitter
            {
                Classes = { "splitter" },
                ResizeDirection = GridResizeDirection.Columns,
                ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                Width = 5,
                MinWidth = 5,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            Grid.SetColumn(vertical, index * 2 - 1);
            Grid.SetRow(vertical, 0);
            grid.Children.Add(vertical);
        }

        Content = grid;
        Refresh();
    }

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
