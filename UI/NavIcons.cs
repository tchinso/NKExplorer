namespace NKExplorer.UI;

/// <summary>Vector glyphs for navigation, toolbar buttons and the sidebar.</summary>
internal static class NavIcons
{
    public const string Home = "M4 11.5 12 4l8 7.5M6.2 10v9.5h11.6V10M10 19.5v-5.5h4v5.5";
    public const string Desktop = "M3.5 5h17v10.5h-17ZM9 20h6M12 15.5V20";
    public const string Documents = "M7 3.5h7l4 4V20a.5.5 0 0 1-.5.5h-10.5A.5.5 0 0 1 7 20ZM13.5 3.5V8H18M10 12h5M10 15.5h5";
    public const string Downloads = "M12 4v10.5M7.5 10.5 12 15l4.5-4.5M5 19.5h14";
    public const string Folder = "M3 6.5c0-1 .8-1.8 1.8-1.8h4.4c.5 0 1 .2 1.3.6l1.2 1.3h7.5c1 0 1.8.8 1.8 1.8V18c0 1-.8 1.8-1.8 1.8H4.8C3.8 19.8 3 19 3 18Z";
    public const string Drive = "M4 7h16v10H4ZM7 13.5h.01M10 13.5h.01M13 13.5h.01M16 13.5h1.5";
    public const string Back = "M15 4.5 7.5 12 15 19.5";
    public const string Forward = "M9 4.5 16.5 12 9 19.5";
    public const string Up = "M12 19.5V4.5M5.5 11 12 4.5 18.5 11";
    public const string Refresh = "M19.5 12a7.5 7.5 0 1 1-2.2-5.3M20 4.5v5h-5";
    public const string ViewList = "M4 6.5h16M4 12h16M4 17.5h16";
    public const string ViewTile = "M4 4h7v7H4ZM13 4h7v7h-7ZM4 13h7v7H4ZM13 13h7v7h-7Z";
    public const string ChevronRight = "M9 5 16 12 9 19";
    public const string ChevronDown = "M5 9 12 16 19 9";
    // Folder with an outward arrow: open the folder in Windows Explorer.
    public const string OpenInExplorer = "M3 7.2c0-.9.7-1.6 1.6-1.6h4.2c.5 0 .9.2 1.2.5l1.2 1.3h7.2c.9 0 1.6.7 1.6 1.6V18c0 .9-.7 1.6-1.6 1.6H4.6C3.7 19.6 3 18.9 3 18ZM12.5 13h5.5M15.2 10.3 18 13l-2.8 2.7";
    // Database cylinder with a magnifier: recursively index this folder.
    public const string IndexFolder = "M4 6.2c0-1.2 3.4-2.2 7.5-2.2S19 5 19 6.2v4.4c0 1.2-3.4 2.2-7.5 2.2S4 11.8 4 10.6ZM4 6.2c0 1.2 3.4 2.2 7.5 2.2s7.5-1 7.5-2.2M4 10.8v6.4c0 1.1 3 2.1 6.9 2.2M17.2 13.5a3.6 3.6 0 1 0 0 7.2 3.6 3.6 0 0 0 0-7.2ZM19.8 19.7 22.4 22.3";
}
