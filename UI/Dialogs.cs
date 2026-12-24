using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

namespace NKExplorer.UI;

/// <summary>Theme-aware prompts and message boxes replacing the WinForms dialogs.</summary>
internal static class Dialogs
{
    public static void Info(Window owner, string title, string message) =>
        Show(owner, title, message, warning: false, confirm: false);

    public static void Warn(Window owner, string title, string message) =>
        Show(owner, title, message, warning: true, confirm: false);

    public static bool Confirm(Window owner, string title, string message) =>
        Show(owner, title, message, warning: true, confirm: true);

    private static bool Show(Window owner, string title, string message, bool warning, bool confirm)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 470,
            SizeToContent = SizeToContent.Height,
            MinHeight = 150,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            ShowInTaskbar = false
        };
        var icon = new PathIcon
        {
            Data = Geometry.Parse(warning
                ? "M12 2 22 20H2ZM11 9h2v5h-2Zm0 6.4h2v2h-2Z"
                : "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20Zm-1 5h2v8h-2Zm0 9.4h2v2h-2Z"),
            Width = 22,
            Height = 22,
            Margin = new Thickness(0, 2, 12, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Foreground = warning ? Brushes.Orange : Brushes.SteelBlue
        };
        var text = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 380
        };
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(22, 22, 22, 8) };
        body.Children.Add(icon);
        Grid.SetColumn(text, 1);
        body.Children.Add(text);

        var ok = new Button { Content = confirm ? "예" : "확인", MinWidth = 78, IsDefault = confirm };
        var cancel = new Button { Content = "아니요", MinWidth = 78, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(22, 10, 22, 18)
        };
        buttons.Children.Add(ok);
        if (confirm) buttons.Children.Add(cancel);
        var layout = new StackPanel();
        layout.Children.Add(body);
        layout.Children.Add(buttons);
        dialog.Content = layout;

        bool accepted = false;
        ok.Click += (_, _) => { accepted = true; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        dialog.ShowDialog(owner);
        return accepted;
    }

    /// <summary>Asks for a single line of text; returns null when cancelled.</summary>
    public static string? Prompt(Window owner, string title, string initialValue)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            ShowInTaskbar = false
        };
        var input = new TextBox { Text = initialValue, Margin = new Thickness(20, 20, 20, 8) };
        var ok = new Button { Content = "확인", MinWidth = 78, IsDefault = true };
        var cancel = new Button { Content = "취소", MinWidth = 78, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(20, 8, 20, 18)
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var layout = new StackPanel();
        layout.Children.Add(input);
        layout.Children.Add(buttons);
        dialog.Content = layout;

        string? result = null;
        ok.Click += (_, _) => { result = input.Text; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Opened += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };
        dialog.ShowDialog(owner);
        return result;
    }
}
