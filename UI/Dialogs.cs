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
        ShowMessage(owner, title, message, warning: false, confirm: false);

    public static void Warn(Window owner, string title, string message) =>
        ShowMessage(owner, title, message, warning: true, confirm: false);

    /// <summary>Asks a yes/no question and waits for the answer; closing the dialog means no.</summary>
    public static async Task<bool> ConfirmAsync(Window owner, string title, string message,
        string okText = "예", string cancelText = "아니요")
    {
        (Window dialog, Button ok, Button cancel) = BuildMessage(owner, title, message, warning: true, confirm: true, okText, cancelText);
        ok.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        return await dialog.ShowDialog<bool>(owner);
    }

    private static void ShowMessage(Window owner, string title, string message, bool warning, bool confirm)
    {
        (Window dialog, Button ok, Button cancel) = BuildMessage(owner, title, message, warning, confirm);
        ok.Click += (_, _) => dialog.Close();
        cancel.Click += (_, _) => dialog.Close();
        _ = dialog.ShowDialog(owner);
    }

    private static (Window Dialog, Button Ok, Button Cancel) BuildMessage(Window owner, string title, string message,
        bool warning, bool confirm, string okText = "예", string cancelText = "아니요")
    {
        var dialog = new Window
        {
            Title = title,
            Icon = owner.Icon,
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

        var ok = new Button { Content = confirm ? okText : "확인", MinWidth = 78, IsDefault = confirm };
        var cancel = new Button { Content = cancelText, MinWidth = 78, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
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
        return (dialog, ok, cancel);
    }

    /// <summary>Asks for a single line of text; returns null when cancelled.</summary>
    public static async Task<string?> PromptAsync(Window owner, string title, string initialValue)
    {
        var dialog = new Window
        {
            Title = title,
            Icon = owner.Icon,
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

        ok.Click += (_, _) => dialog.Close(input.Text);
        cancel.Click += (_, _) => dialog.Close(string.Empty);
        dialog.Opened += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };
        string? result = await dialog.ShowDialog<string?>(owner);
        return string.IsNullOrEmpty(result) ? null : result;
    }
}
