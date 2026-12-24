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
