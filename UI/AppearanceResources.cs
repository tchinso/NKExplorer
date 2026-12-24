using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using NKExplorer.Configuration;

namespace NKExplorer.UI;

/// <summary>Applies window-scoped font, spacing and area-background preferences as dynamic resources.</summary>
internal static class AppearanceResources
{
    internal const string DefaultFontFamily = "Malgun Gothic, Segoe UI, Noto Sans KR";

    internal static readonly string[] AreaBackgroundKeys =
    [
        "TabAreaBackgroundBrush", "SidebarBackgroundBrush", "ExplorerBackgroundBrush",
        "NavigationBackgroundBrush", "StatusBackgroundBrush"
    ];

    internal static void Apply(Window window, UserSettings settings)
    {
        double font = Math.Clamp(settings.FontSize, 10, 24);
        window.FontFamily = new FontFamily(string.IsNullOrWhiteSpace(settings.FontFamilyName)
            ? DefaultFontFamily : settings.FontFamilyName!);
        window.FontSize = font;

        window.Resources["AppFontSize"] = font;
        window.Resources["CellFontSize"] = Math.Max(8, font - 0.5);
        window.Resources["HeaderFontSize"] = Math.Max(8, font - 1);
        window.Resources["SectionFontSize"] = Math.Max(8, font - 1.5);
        window.Resources["TileDetailFontSize"] = Math.Max(8, font - 2);
        window.Resources["StatusFontSize"] = Math.Max(8, font - 1);
        window.Resources["ItemFontWeight"] = settings.BoldFont ? FontWeight.Bold : FontWeight.Normal;

        window.Resources["ControlHeight"] = font + 19;
        window.Resources["SearchInnerHeight"] = font + 17;
        window.Resources["HeaderRowHeight"] = font + 15;
        window.Resources["ListItemHeight"] = font + 17;
        window.Resources["NavItemHeight"] = font + 19;
        window.Resources["StatusBarHeight"] = font + 15;
        window.Resources["TabBarHeight"] = font + 29;

        double listSpacing = Math.Clamp(settings.ListItemSpacing, 0, 24) / 2.0;
        window.Resources["ListItemMargin"] = new Thickness(4, listSpacing, 4, listSpacing);
        double sidebarSpacing = Math.Clamp(settings.SidebarItemSpacing, 0, 24);
        window.Resources["SidebarItemMargin"] = new Thickness(0, 0, 0, sidebarSpacing);
        double tabSpacing = Math.Clamp(settings.TabSpacing, 0, 24);
        window.Resources["TabItemMargin"] = new Thickness(0, 4, tabSpacing, 0);

        int tileSpacing = Math.Clamp(settings.TileItemSpacing, 0, 24);
        double size = Math.Clamp(settings.TileSize, 76, 244);
        double tileWidth = size + tileSpacing;
        window.Resources["TileItemWidth"] = tileWidth;
        window.Resources["TileItemMargin"] = new Thickness(tileSpacing / 2.0);
        window.Resources["TileItemCellWidth"] = tileWidth + tileSpacing;
        window.Resources["TileImageSize"] = size - 28;
        window.Resources["TileIconSize"] = (size - 28) * 52 / 96;
    }

    /// <summary>Applies the four configurable area backgrounds and per-area text contrast.</summary>
    internal static void ApplyAreaBackgrounds(MainWindow window, UserSettings settings)
    {
        ApplyAreaBackground(window, window.TabAreaBorder, "TabAreaBackgroundBrush", settings.TabBackground);
        ApplyAreaBackground(window, window.SidebarBorder, "SidebarBackgroundBrush", settings.SidebarBackground);
        ApplyAreaBackground(window, window.ExplorerBorder, "ExplorerBackgroundBrush", settings.ExplorerBackground);
        ApplyAreaBackground(window, window.NavigationBorder, "NavigationBackgroundBrush", settings.NavigationBackground);
        ApplyAreaBackground(window, window.StatusBorder, "StatusBackgroundBrush", settings.StatusBackground);
        ApplyRecentFolderColors(window, settings);
    }

    /// <summary>
    /// Applies the full-row recent-folder highlight color and a contrasting text
    /// color. With no custom highlight color and a customized explorer background,
    /// the default highlight follows that background's brightness; otherwise the
    /// theme dictionary supplies the default.
    /// </summary>
    private static void ApplyRecentFolderColors(MainWindow window, UserSettings settings)
    {
        Border? explorer = window.ExplorerBorder;
        if (explorer is null) return;
        explorer.Resources.Remove("RecentFolderBrush");
        explorer.Resources.Remove("RecentFolderHoverBrush");
        explorer.Resources.Remove("RecentFolderForegroundBrush");
        string? custom = SettingsStore.NormalizeColor(settings.RecentFolderBackground);
        Color? color = custom is null ? null : Color.Parse(custom);
        if (color is null)
        {
            string? explorerColor = SettingsStore.NormalizeColor(settings.ExplorerBackground);
            if (explorerColor is null) return;
            color = Color.Parse(RelativeLuminance(Color.Parse(explorerColor)) > 0.42 ? "#B9DCFF" : "#245781");
        }
        Color background = color.Value;
        bool lightBackground = RelativeLuminance(background) > 0.42;
        explorer.Resources["RecentFolderBrush"] = new SolidColorBrush(background);
        explorer.Resources["RecentFolderHoverBrush"] = new SolidColorBrush(Mix(background,
            lightBackground ? Colors.Black : Colors.White, 0.08));
        explorer.Resources["RecentFolderForegroundBrush"] = new SolidColorBrush(ContrastForeground(background));
    }

    private static Color ContrastForeground(Color background)
    {
        double luminance = RelativeLuminance(background);
        double whiteContrast = 1.05 / (luminance + 0.05);
        double blackContrast = (luminance + 0.05) / 0.05;
        return whiteContrast >= blackContrast ? Colors.White : Colors.Black;
    }

    private static void ApplyAreaBackground(Window window, Border? area, string brushKey, string? colorText)
    {
        if (area is null) return;
        area.Resources.Clear();
        string? normalized = SettingsStore.NormalizeColor(colorText);
        if (normalized is null)
        {
            window.Resources.Remove(brushKey);
            return;
        }

        Color background = Color.Parse(normalized);
        window.Resources[brushKey] = new SolidColorBrush(background);
        bool lightBackground = RelativeLuminance(background) > 0.42;
        // A custom dark area in a light theme would otherwise keep dark text.
        area.Resources["TextPrimaryBrush"] = new SolidColorBrush(Color.Parse(lightBackground ? "#1D2330" : "#F2F5FA"));
        area.Resources["TextSecondaryBrush"] = new SolidColorBrush(Color.Parse(lightBackground ? "#5C6675" : "#B4BFCE"));
        area.Resources["SubtleHoverBrush"] = new SolidColorBrush(Mix(background, lightBackground ? Colors.Black : Colors.White, 0.07));
        area.Resources["SubtlePressedBrush"] = new SolidColorBrush(Mix(background, lightBackground ? Colors.Black : Colors.White, 0.13));
        area.Resources["ListBoxItemBackgroundPointerOver"] = new SolidColorBrush(Mix(background, lightBackground ? Colors.Black : Colors.White, 0.08));
        area.Resources["ListBoxItemBackgroundSelected"] = new SolidColorBrush(Mix(background, Color.Parse(lightBackground ? "#1A6FD4" : "#4E9EFA"), lightBackground ? 0.18 : 0.30));
        area.Resources["ListBoxItemBackgroundSelectedPointerOver"] = new SolidColorBrush(Mix(background, Color.Parse(lightBackground ? "#1A6FD4" : "#4E9EFA"), lightBackground ? 0.25 : 0.38));
        area.Resources["ListBoxItemBackgroundSelectedPressed"] = new SolidColorBrush(Mix(background, Color.Parse(lightBackground ? "#1A6FD4" : "#4E9EFA"), lightBackground ? 0.30 : 0.44));
        area.Resources["SelectedRowBrush"] = new SolidColorBrush(Mix(background, Color.Parse(lightBackground ? "#1A6FD4" : "#4E9EFA"), lightBackground ? 0.18 : 0.30));
        area.Resources["PanelBorderBrush"] = new SolidColorBrush(Mix(background, lightBackground ? Colors.Black : Colors.White, 0.14));
        area.Resources["ContentBackgroundBrush"] = new SolidColorBrush(Mix(background, lightBackground ? Colors.White : Colors.Black, 0.35));
        area.Resources["HeaderBackgroundBrush"] = new SolidColorBrush(Mix(background, lightBackground ? Colors.Black : Colors.White, 0.04));
        area.Resources["AccentBrush"] = new SolidColorBrush(Color.Parse(lightBackground ? "#1A6FD4" : "#6AAEFF"));
    }

    private static Color Mix(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        byte Channel(byte a, byte b) => (byte)Math.Round(a + (b - a) * amount);
        return Color.FromArgb(255, Channel(from.R, to.R), Channel(from.G, to.G), Channel(from.B, to.B));
    }

    private static double RelativeLuminance(Color color)
    {
        static double Linear(byte channel)
        {
            double value = channel / 255.0;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }
}
