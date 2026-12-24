namespace NKExplorer.Configuration;

/// <summary>Preferences kept between NKExplorer sessions.</summary>
public sealed class UserSettings
{
    public string? LastLocation { get; set; }

    public bool ShowHiddenFiles { get; set; }

    public bool UseTileView { get; set; }

    public List<string> FavoriteFolders { get; set; } = [];

    public HashSet<string> ContextMenuFavoriteIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> OpenTabs { get; set; } = [];

    public int ActiveTabIndex { get; set; }

    public WindowPlacement? Window { get; set; }

    public bool AlwaysRunAsAdministrator { get; set; }

    public bool EnableLongPaths { get; set; } = true;

    public bool SingleClickOpen { get; set; }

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

    public int SidebarItemSpacing { get; set; }

    public int TabSpacing { get; set; } = 2;

    public string? TabBackground { get; set; }

    public string? SidebarBackground { get; set; }

    public string? ExplorerBackground { get; set; }

    public string? NavigationBackground { get; set; }

    public string? StatusBackground { get; set; }

    public List<TabLayoutSettings> TabLayouts { get; set; } = [];
}

/// <summary>One tab's split panes, stored so a session restores every pane.</summary>
public sealed class TabLayoutSettings
{
    public List<string> Paths { get; set; } = [];

    public int ActivePaneIndex { get; set; }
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
