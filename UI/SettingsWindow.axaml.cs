using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using NKExplorer.Configuration;
using NKExplorer.Shell;

namespace NKExplorer.UI;

/// <summary>Edits a copy of the preferences and returns it only when the user confirms.</summary>
public partial class SettingsWindow : Window
{
    private const string SystemFontLabel = "시스템 기본값";
    private readonly List<ColorRow> colorRows = [];
    private readonly UserSettings source;
    private readonly IAdministratorShortcutService shortcutService;
    private bool shortcutBusy;

    public SettingsWindow() : this(new UserSettings()) { }

    internal SettingsWindow(UserSettings settings, IAdministratorShortcutService? shortcutService = null)
    {
        source = settings;
        this.shortcutService = shortcutService ?? DesktopAdministratorShortcut.CreateDefault();
        InitializeComponent();
        PopulateFonts();
        BuildColorRows();
        LoadFields(settings);
        SetShortcutButtonsEnabled(false);
        Opened += async (_, _) => await RefreshShortcutStatusAsync();
    }

    /// <summary>The confirmed preferences, or null when the dialog was cancelled.</summary>
    internal UserSettings? Result { get; private set; }

    /// <summary>Raised when the confirmation has been accepted; tests can inspect the result.</summary>
    internal UserSettings BuildResult() => new()
    {
        ShowHiddenFiles = HiddenBox.IsChecked == true,
        UseTileView = TileBox.IsChecked == true,
        AlwaysRunAsAdministrator = AlwaysAdminBox.IsChecked == true,
        EnableLongPaths = LongPathsBox.IsChecked == true,
        SingleClickOpen = SingleClickBox.IsChecked == true,
        DoubleClickBackgroundUp = BackgroundUpBox.IsChecked == true,
        PreviewCacheSizeMB = ReadInt(CacheSizeBox, 256),
        HighlightRecentFolders = HighlightRecentBox.IsChecked == true,
        SaveRecentOnExit = SaveRecentBox.IsChecked == true,
        RecentLimit = ReadInt(RecentLimitBox, 20),
        FontFamilyName = FontFamilyBox.SelectedItem is string family && family != SystemFontLabel ? family : null,
        FontSize = ReadInt(FontSizeBox, 13),
        BoldFont = BoldBox.IsChecked == true,
        ListItemSpacing = ReadInt(ListSpacingBox, 2),
        TileItemSpacing = ReadInt(TileSpacingBox, 8),
        SidebarItemSpacing = ReadInt(SidebarSpacingBox, 0),
        TabSpacing = ReadInt(TabSpacingBox, 2),
        TabBackground = ReadColor("TabBackground"),
        SidebarBackground = ReadColor("SidebarBackground"),
        ExplorerBackground = ReadColor("ExplorerBackground"),
        NavigationBackground = ReadColor("NavigationBackground"),
        StatusBackground = ReadColor("StatusBackground")
        , RecentFolderBackground = ReadColor("RecentFolderBackground")
    };

    private void LoadFields(UserSettings s)
    {
        AlwaysAdminBox.IsChecked = s.AlwaysRunAsAdministrator;
        LongPathsBox.IsChecked = s.EnableLongPaths;
        SingleClickBox.IsChecked = s.SingleClickOpen;
        BackgroundUpBox.IsChecked = s.DoubleClickBackgroundUp;
        HiddenBox.IsChecked = s.ShowHiddenFiles;
        TileBox.IsChecked = s.UseTileView;
        HighlightRecentBox.IsChecked = s.HighlightRecentFolders;
        SaveRecentBox.IsChecked = s.SaveRecentOnExit;
        RecentLimitBox.Value = Math.Clamp(s.RecentLimit, 5, 50);
        CacheSizeBox.Value = Math.Clamp(s.PreviewCacheSizeMB, 32, 2048);
        FontSizeBox.Value = Math.Clamp(s.FontSize, 10, 24);
        BoldBox.IsChecked = s.BoldFont;
        ListSpacingBox.Value = Math.Clamp(s.ListItemSpacing, 0, 24);
        TileSpacingBox.Value = Math.Clamp(s.TileItemSpacing, 0, 24);
        SidebarSpacingBox.Value = Math.Clamp(s.SidebarItemSpacing, 0, 24);
        TabSpacingBox.Value = Math.Clamp(s.TabSpacing, 0, 24);
        FontFamilyBox.SelectedItem = string.IsNullOrWhiteSpace(s.FontFamilyName) ? SystemFontLabel : s.FontFamilyName;
        foreach (ColorRow row in colorRows) row.Input.Text = ColorOf(s, row.Key) ?? string.Empty;
        ErrorText.IsVisible = false;
    }

    private void PopulateFonts()
    {
        var names = new List<string> { SystemFontLabel };
        try
        {
            names.AddRange(FontManager.Current.SystemFonts.Select(font => font.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException)
        {
            // Without a font manager only the system default remains selectable.
        }
        if (!string.IsNullOrWhiteSpace(source.FontFamilyName) && !names.Contains(source.FontFamilyName, StringComparer.OrdinalIgnoreCase))
            names.Add(source.FontFamilyName!);
        FontFamilyBox.ItemsSource = names;
        FontFamilyBox.SelectedItem = SystemFontLabel;
    }

    private void BuildColorRows()
    {
        AddColorRow("TabBackground", "탭 화면");
        AddColorRow("SidebarBackground", "왼쪽 사이드패널");
        AddColorRow("ExplorerBackground", "탐색기 목록");
        AddColorRow("NavigationBackground", "탐색ㆍ주소 표시줄");
        AddColorRow("StatusBackground", "상태 표시줄");
        AddColorRow("RecentFolderBackground", "최근 폴더 강조");
    }

    private void AddColorRow(string key, string label)
    {
        var input = new TextBox { Width = 120, PlaceholderText = "#RRGGBB", VerticalAlignment = VerticalAlignment.Center };
        var swatch = new Border
        {
            Width = 36, Height = 24, BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.Parse("#808080")), VerticalAlignment = VerticalAlignment.Center
        };
        var reset = new Button { Content = "기본값", MinWidth = 72 };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("150,Auto,12,Auto,*,Auto") };
        var caption = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(caption);
        Grid.SetColumn(input, 1);
        row.Children.Add(input);
        Grid.SetColumn(swatch, 3);
        row.Children.Add(swatch);
        Grid.SetColumn(reset, 5);
        row.Children.Add(reset);
        ColorPanel.Children.Add(row);

        ColorRow colorRow = new(key, input, swatch);
        colorRows.Add(colorRow);
        input.TextChanged += (_, _) => UpdateSwatch(colorRow);
        reset.Click += (_, _) => input.Text = string.Empty;
        UpdateSwatch(colorRow);
    }

    private static void UpdateSwatch(ColorRow row)
    {
        string? color = SettingsStore.NormalizeColor(row.Input.Text);
        if (color is null)
        {
            row.Swatch.Background = Brushes.Transparent;
            row.Swatch.Opacity = string.IsNullOrWhiteSpace(row.Input.Text) ? 0.35 : 1;
        }
        else
        {
            row.Swatch.Background = new SolidColorBrush(Color.Parse(color));
            row.Swatch.Opacity = 1;
        }
    }

    private string? ColorOf(UserSettings s, string key) => key switch
    {
        "TabBackground" => s.TabBackground,
        "SidebarBackground" => s.SidebarBackground,
        "ExplorerBackground" => s.ExplorerBackground,
        "NavigationBackground" => s.NavigationBackground,
        "StatusBackground" => s.StatusBackground,
        "RecentFolderBackground" => s.RecentFolderBackground,
        _ => null
    };

    private string? ReadColor(string key)
    {
        ColorRow? row = colorRows.FirstOrDefault(item => item.Key == key);
        return row is null ? null : SettingsStore.NormalizeColor(row.Input.Text);
    }

    private static int ReadInt(NumericUpDown box, int fallback) =>
        box.Value is decimal value ? (int)Math.Clamp(Math.Round(value), box.Minimum, box.Maximum) : fallback;

    private void OnDefaults(object? sender, RoutedEventArgs e) =>
        LoadFields(new UserSettings());

    private async void OnCreateShortcut(object? sender, RoutedEventArgs e)
    {
        if (shortcutBusy) return;
        await RunShortcutActionAsync(shortcutService.Create);
    }

    private async void OnRemoveShortcut(object? sender, RoutedEventArgs e)
    {
        if (shortcutBusy) return;
        await RunShortcutActionAsync(shortcutService.Remove);
    }

    private async Task RunShortcutActionAsync(Func<AdministratorShortcutResult> action)
    {
        shortcutBusy = true;
        SetShortcutButtonsEnabled(false);
        string? message;
        try
        {
            AdministratorShortcutResult result = await Task.Run(action);
            message = result.Message;
        }
        catch (Exception exception)
        {
            message = "바로가기 작업을 완료하지 못했습니다: " + exception.Message;
        }
        shortcutBusy = false;
        await RefreshShortcutStatusAsync(message);
    }

    /// <summary>Queries the task and shortcut state off the UI thread and enables only valid actions.</summary>
    private async Task RefreshShortcutStatusAsync(string? message = null)
    {
        if (shortcutBusy)
        {
            if (!string.IsNullOrEmpty(message)) ShortcutStatusText.Text = message;
            return;
        }
        shortcutBusy = true;
        SetShortcutButtonsEnabled(false);
        try
        {
            if (!string.IsNullOrEmpty(message)) ShortcutStatusText.Text = message;
            AdministratorShortcutStatus status = await Task.Run(shortcutService.GetStatus);
            if (string.IsNullOrEmpty(message)) ShortcutStatusText.Text = status.Message;
            CreateShortcutButton.IsEnabled = status.State is AdministratorShortcutState.Missing or AdministratorShortcutState.Outdated;
            RemoveShortcutButton.IsEnabled = status.State is AdministratorShortcutState.Current or AdministratorShortcutState.Outdated;
        }
        catch (Exception exception)
        {
            if (string.IsNullOrEmpty(message)) ShortcutStatusText.Text = "바로가기 상태를 확인하지 못했습니다: " + exception.Message;
        }
        finally
        {
            shortcutBusy = false;
        }
    }

    private void SetShortcutButtonsEnabled(bool enabled)
    {
        CreateShortcutButton.IsEnabled = enabled;
        RemoveShortcutButton.IsEnabled = enabled;
    }

    private void OnOk(object? sender, RoutedEventArgs e)
    {
        foreach (ColorRow row in colorRows)
        {
            string text = row.Input.Text?.Trim() ?? string.Empty;
            if (text.Length > 0 && SettingsStore.NormalizeColor(text) is null)
            {
                ErrorText.Text = "색상은 #RRGGBB 형식(예: #1A2B3C)으로 입력하거나 비워 두세요.";
                ErrorText.IsVisible = true;
                row.Input.Focus();
                row.Input.SelectAll();
                return;
            }
        }
        ErrorText.IsVisible = false;
        Result = BuildResult();
        Close(Result);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private sealed record ColorRow(string Key, TextBox Input, Border Swatch);
}
