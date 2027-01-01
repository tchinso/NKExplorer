namespace NKExplorer.Configuration;

/// <summary>Preferences kept between NKExplorer sessions.</summary>
public sealed class UserSettings
{
    public string? LastLocation { get; set; }

    public bool ShowHiddenFiles { get; set; }

    public bool UseTileView { get; set; }

    public List<string> FavoriteFolders { get; set; } = [];

    public HashSet<string> ContextMenuFavoriteIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Display order of app commands and starred Windows shell commands.</summary>
    public List<string> ContextMenuFavoriteOrder { get; set; } = [];

    /// <summary>Last known labels, so command favorites remain recognizable in settings.</summary>
    public Dictionary<string, string> ContextMenuFavoriteLabels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> OpenTabs { get; set; } = [];

    public int ActiveTabIndex { get; set; }

    public WindowPlacement? Window { get; set; }

    public bool AlwaysRunAsAdministrator { get; set; }

    public bool EnableDebugLogging { get; set; }

    public bool EnableLongPaths { get; set; } = true;

    public bool SingleClickOpen { get; set; }

    /// <summary>In single-click mode, use double-click for properties instead of rename.</summary>
    public bool SingleClickDoubleClickProperties { get; set; }

    public bool DoubleClickBackgroundUp { get; set; }

    public int PreviewCacheSizeMB { get; set; } = 256;

    public bool HighlightRecentFolders { get; set; } = true;

    public bool SaveRecentOnExit { get; set; }

    public int RecentLimit { get; set; } = 20;

    public string? FontFamilyName { get; set; }

    public int FontSize { get; set; } = 13;

    public bool BoldFont { get; set; }

    public int ListItemSpacing { get; set; } = 2;

    public int TileItemSpacing { get; set; } = 8;

    /// <summary>Tile width before the configured spacing is added.</summary>
    public int TileSize { get; set; } = 124;

    public int SidebarItemSpacing { get; set; }

    public int TabSpacing { get; set; } = 2;

    public string? TabBackground { get; set; }

    public string? SidebarBackground { get; set; }

    public string? ExplorerBackground { get; set; }

    public string? NavigationBackground { get; set; }

    public string? StatusBackground { get; set; }

    public string? RecentFolderBackground { get; set; }

    public List<TabLayoutSettings> TabLayouts { get; set; } = [];
}

/// <summary>One tab's split panes, stored so a session restores every pane.</summary>
public sealed class TabLayoutSettings
{
    public const int MaxPanes = 3;

    public List<string> Paths { get; set; } = [];

    public int ActivePaneIndex { get; set; }

    /// <summary>
    /// Removes blank paths, limits the layout to three vertical panes and keeps
    /// the active pane (mapping a former fourth pane to the last remaining slot).
    /// Duplicate paths are intentional independent views and are preserved.
    /// </summary>
    public static TabLayoutSettings? Normalize(TabLayoutSettings? layout)
    {
        if (layout is null) return null;
        var saved = layout.Paths ?? [];
        int savedPane = Math.Clamp(layout.ActivePaneIndex, 0, Math.Max(0, saved.Count - 1));
        int mappedPane = saved.Take(savedPane + 1).Count(path => !string.IsNullOrWhiteSpace(path)) - 1;
        var paths = saved.Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
        if (paths.Count == 0) return null;
        if (paths.Count > MaxPanes)
        {
            if (mappedPane >= MaxPanes)
            {
                paths = [paths[0], paths[1], paths[mappedPane]];
                mappedPane = MaxPanes - 1;
            }
            else paths = paths.Take(MaxPanes).ToList();
        }
        return new TabLayoutSettings
        {
            Paths = paths,
            ActivePaneIndex = Math.Clamp(mappedPane, 0, paths.Count - 1)
        };
    }
}

/// <summary>Window position in screen coordinates and maximized state.</summary>
public sealed class WindowPlacement
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Maximized { get; set; }
}
