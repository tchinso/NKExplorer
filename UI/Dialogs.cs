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

    /// <summary>Prompts for a file or folder name, preserving file extensions by default.</summary>
    public static async Task<string?> PromptRenameAsync(Window owner, string initialValue, bool isDirectory)
    {
        (Window dialog, TextBox input, _, _, _) = BuildRenamePrompt(owner, initialValue, isDirectory);
        dialog.Opened += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };
        string? result = await dialog.ShowDialog<string?>(owner);
        return string.IsNullOrEmpty(result) ? null : result;
    }

    internal static (Window Dialog, TextBox Input, CheckBox IncludeExtension, Button Ok, Button Cancel)
        BuildRenamePrompt(Window owner, string initialValue, bool isDirectory)
    {
        var dialog = new Window
        {
            Title = "이름 바꾸기",
            Icon = owner.Icon,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            ShowInTaskbar = false
        };
        string extension = isDirectory ? string.Empty : FileExtension(initialValue);
        var input = new TextBox { Text = initialValue[..(initialValue.Length - extension.Length)], Margin = new Thickness(20, 20, 20, 8) };
        var includeExtension = new CheckBox
        {
            Content = "파일 확장자 포함",
            IsChecked = false,
            IsVisible = !isDirectory,
            Margin = new Thickness(20, 0, 20, 0)
        };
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
        layout.Children.Add(includeExtension);
        layout.Children.Add(buttons);
        dialog.Content = layout;

        includeExtension.IsCheckedChanged += (_, _) =>
        {
            string value = input.Text ?? string.Empty;
            if (includeExtension.IsChecked == true)
                input.Text = value + extension;
            else
            {
                extension = FileExtension(value);
                input.Text = value[..(value.Length - extension.Length)];
            }
        };
        ok.Click += (_, _) =>
        {
            string value = input.Text ?? string.Empty;
            // Keep a blank base name blank so normal validation rejects it.
            dialog.Close(includeExtension.IsChecked == true || string.IsNullOrWhiteSpace(value) ? value : value + extension);
        };
        cancel.Click += (_, _) => dialog.Close(string.Empty);
        return (dialog, input, includeExtension, ok, cancel);
    }

    // A single leading dot is part of a dotfile's name, not an extension.
    private static string FileExtension(string value)
    {
        int dot = value.LastIndexOf('.');
        return dot > 0 ? value[dot..] : string.Empty;
    }
}
