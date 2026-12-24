namespace NKExplorer.UI;

/// <summary>
/// One tab's split layout: up to four independently navigating ExplorerTabs and
/// the index of the active pane. Layouts are 1, 2 (left/right), 3 (full-height
/// left plus right top/bottom) and 4 (2x2, row-major).
/// </summary>
internal sealed class ExplorerWorkspace : IDisposable
{
    public const int MaxPanes = 4;

    private readonly Func<ExplorerTab> createPane;
    private readonly List<ExplorerTab> panes = [];
    private int activePaneIndex;
    private int lastRightPaneIndex = 1;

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
        if (panes.Count == 3 && index is 1 or 2) lastRightPaneIndex = index;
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

        lastRightPaneIndex = Math.Clamp(lastRightPaneIndex, 1, Math.Max(1, panes.Count - 1));
        Changed?.Invoke();
    }

    /// <summary>
    /// Replaces the single initial pane with saved paths and an active index for
    /// session restore. Additional panes are created lazily as pending paths, so
    /// an inactive tab does not read its folders until it becomes active.
    /// </summary>
    internal void Restore(IReadOnlyList<string> paths, int activeIndex)
    {
        var valid = paths.Where(path => !string.IsNullOrWhiteSpace(path)).Take(MaxPanes).ToList();
        if (valid.Count == 0) return;
        panes[0].SetPendingPath(valid[0]);
        for (int index = 1; index < valid.Count; index++)
        {
            ExplorerTab pane = createPane();
            pane.SetPendingPath(valid[index]);
            panes.Add(pane);
            PaneAdded?.Invoke(pane);
        }
        activePaneIndex = Math.Clamp(activeIndex, 0, panes.Count - 1);
        Changed?.Invoke();
    }

    /// <summary>
    /// The pane that "open in the left/right view" targets for the given source
    /// pane. Returns null when the workspace has a single view.
    /// </summary>
    internal ExplorerTab? TargetForOpen(bool openInLeft, ExplorerTab source)
    {
        int sourceIndex = panes.IndexOf(source);
        if (sourceIndex < 0 || panes.Count <= 1) return null;
        if (panes.Count == 2) return panes[openInLeft ? 0 : 1];
        if (panes.Count == 4)
        {
            int row = sourceIndex / 2;
            return panes[row * 2 + (openInLeft ? 0 : 1)];
        }
        // 3 panes: index 0 is the full-height left view, 1 and 2 are the right column.
        if (sourceIndex == 0)
        {
            if (openInLeft) return source;
            int target = lastRightPaneIndex is 1 or 2 ? lastRightPaneIndex : 1;
            return panes[Math.Min(target, panes.Count - 1)];
        }
        return openInLeft ? panes[0] : source;
    }

    /// <summary>Layout position of a pane for 2/3/4-pane hosts: row-major logical slot.</summary>
    internal static (int Row, int Column, int RowSpan, int ColumnSpan) SlotOf(int paneCount, int index) =>
        (paneCount, index) switch
        {
            (2, 0) => (0, 0, 1, 1),
            (2, 1) => (0, 2, 1, 1),
            (3, 0) => (0, 0, 3, 1),
            (3, 1) => (0, 2, 1, 1),
            (3, 2) => (2, 2, 1, 1),
            (4, 0) => (0, 0, 1, 1),
            (4, 1) => (0, 2, 1, 1),
            (4, 2) => (2, 0, 1, 1),
            (4, 3) => (2, 2, 1, 1),
            _ => (0, 0, 1, 1)
        };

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
