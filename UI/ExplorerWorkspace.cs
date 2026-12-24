using NKExplorer.Configuration;

namespace NKExplorer.UI;

/// <summary>
/// One tab's split layout: up to three independently navigating ExplorerTabs
/// shown as vertical columns, plus the index of the active pane.
/// </summary>
internal sealed class ExplorerWorkspace : IDisposable
{
    public const int MaxPanes = TabLayoutSettings.MaxPanes;

    private readonly Func<ExplorerTab> createPane;
    private readonly List<ExplorerTab> panes = [];
    private int activePaneIndex;

    internal ExplorerWorkspace(Func<ExplorerTab> createPane)
    {
        this.createPane = createPane ?? throw new ArgumentNullException(nameof(createPane));
        panes.Add(createPane());
    }

    internal IReadOnlyList<ExplorerTab> Panes => panes;

    internal int ActivePaneIndex => Math.Clamp(activePaneIndex, 0, Math.Max(0, panes.Count - 1));

    internal ExplorerTab ActivePane => panes[ActivePaneIndex];

    internal bool IsSplit => panes.Count > 1;

    /// <summary>The view host for this workspace; created and detached by the window.</summary>
    internal SplitViewHost? Host { get; set; }

    /// <summary>Raised when the active pane or split count changes.</summary>
    internal event Action? Changed;

    internal event Action<ExplorerTab>? PaneAdded;

    internal event Action<ExplorerTab>? PaneDiscarded;

    internal void Select(int index)
    {
        if (index < 0 || index >= panes.Count || index == activePaneIndex) return;
        activePaneIndex = index;
        Changed?.Invoke();
    }

    internal void Select(ExplorerTab pane)
    {
        int index = panes.IndexOf(pane);
        if (index >= 0) Select(index);
    }

    /// <summary>Grows with fresh views of the active path; shrinks preserving the active view.</summary>
    internal void SetSplitCount(int count)
    {
        count = Math.Clamp(count, 1, MaxPanes);
        if (count == panes.Count) return;

        if (count > panes.Count)
        {
            string? sourcePath = ActivePane.CurrentPath ?? ActivePane.PendingPath;
            while (panes.Count < count)
            {
                ExplorerTab pane = createPane();
                if (!string.IsNullOrWhiteSpace(sourcePath)) pane.SetPendingPath(sourcePath);
                panes.Add(pane);
                PaneAdded?.Invoke(pane);
            }
        }
        else
        {
            ExplorerTab active = ActivePane;
            var keep = new List<ExplorerTab>();
            for (int index = 0; index < count - 1 && index < panes.Count; index++) keep.Add(panes[index]);
            if (!keep.Contains(active)) keep.Add(active);
            for (int index = 0; index < panes.Count && keep.Count < count; index++)
            {
                if (!keep.Contains(panes[index])) keep.Add(panes[index]);
            }
            var discarded = panes.Where(pane => !keep.Contains(pane)).ToList();
            foreach (ExplorerTab pane in discarded)
            {
                PaneDiscarded?.Invoke(pane);
                pane.Dispose();
            }
            panes.Clear();
            panes.AddRange(keep);
            activePaneIndex = Math.Clamp(panes.IndexOf(active), 0, panes.Count - 1);
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// Replaces the single initial pane with saved paths and an active index for
    /// session restore. Additional panes are created lazily as pending paths, so
    /// an inactive tab does not read its folders until it becomes active.
    /// </summary>
    internal void Restore(IReadOnlyList<string> paths, int activeIndex)
    {
        TabLayoutSettings? layout = TabLayoutSettings.Normalize(new TabLayoutSettings
        {
            Paths = paths.ToList(),
            ActivePaneIndex = activeIndex
        });
        if (layout is null) return;
        panes[0].SetPendingPath(layout.Paths[0]);
        for (int index = 1; index < layout.Paths.Count; index++)
        {
            ExplorerTab pane = createPane();
            pane.SetPendingPath(layout.Paths[index]);
            panes.Add(pane);
            PaneAdded?.Invoke(pane);
        }
        activePaneIndex = Math.Clamp(layout.ActivePaneIndex, 0, panes.Count - 1);
        Changed?.Invoke();
    }

    /// <summary>
    /// The pane that "open in the left/right view" targets for the given source
    /// pane: the leftmost or rightmost column. Returns null for a single view or
    /// a pane that is no longer part of this workspace.
    /// </summary>
    internal ExplorerTab? TargetForOpen(bool openInLeft, ExplorerTab source)
    {
        if (panes.Count <= 1 || !panes.Contains(source)) return null;
        return openInLeft ? panes[0] : panes[^1];
    }

    /// <summary>Layout position of a pane: every pane occupies one full-height column.</summary>
    internal static (int Row, int Column, int RowSpan, int ColumnSpan) SlotOf(int paneCount, int index) =>
        (0, Math.Clamp(index, 0, Math.Max(0, paneCount - 1)) * 2, 1, 1);

    public void Dispose()
    {
        Host?.Dispose();
        Host = null;
        foreach (ExplorerTab pane in panes.ToArray())
        {
            if (pane.IsDisposed) continue;
            PaneDiscarded?.Invoke(pane);
            pane.Dispose();
        }
        panes.Clear();
        activePaneIndex = 0;
    }
}
