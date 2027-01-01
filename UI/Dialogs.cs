using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using System.Reflection;
using System.Text;
using NKExplorer.FileOperations;
using NKExplorer.Diagnostics;

namespace NKExplorer.UI;

/// <summary>Theme-aware prompts and message boxes replacing the WinForms dialogs.</summary>
internal static class Dialogs
{
    public static void Info(Window owner, string title, string message) =>
        ShowMessage(owner, title, message, warning: false, confirm: false);

    public static void Warn(Window owner, string title, string message) =>
        ShowMessage(owner, title, message, warning: true, confirm: false);

    /// <summary>
    /// Warning with a single confirm button. Returns true only when the user
    /// explicitly confirms; closing with X or Esc returns false so callers can
    /// keep durable recovery records for the next launch.
    /// </summary>
    public static async Task<bool> WarnAsync(Window owner, string title, string message)
    {
        DebugLog.Event("warning", $"{title}: {message}");
        try
        {
            (Window dialog, Button ok, Button cancel) =
                BuildMessage(owner, title, message, warning: true, confirm: false);
            ok.Click += (_, _) => dialog.Close(true);
            cancel.Click += (_, _) => dialog.Close(false);
            return await dialog.ShowDialog<bool>(owner);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException
            or InvalidCastException)
        {
            return false;
        }
    }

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
        if (warning) DebugLog.Event("warning", $"{title}: {message}");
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

    /// <summary>
    /// Shows every unconfirmed transfer record in one scrollable window. Only the
    /// explicit confirm button returns true; closing via X treats the records as
    /// not yet acknowledged so they remain for the next launch.
    /// </summary>
    public static async Task<bool> ShowTransferRecoveryAsync(Window owner, IReadOnlyList<TransferRecoveryIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(issues);
        if (issues.Count == 0) return false;

        var dialog = new Window
        {
            Title = "파일 작업 확인",
            Icon = owner.Icon,
            Width = 720,
            Height = 520,
            MinWidth = 520,
            MinHeight = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = true,
            ShowInTaskbar = false
        };
        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Margin = new Thickness(22, 20, 22, 18)
        };
        var intro = new TextBlock
        {
            Text = "이전 파일 작업이 완료되었는지 확인할 수 없습니다.\n대상에 일부만 복사된 파일이 있을 수 있습니다. 원본과 대상을 확인하세요.",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        };
        layout.Children.Add(intro);

        var items = new StackPanel { Spacing = 12, Margin = new Thickness(0, 0, 10, 0) };
        foreach (TransferRecoveryIssue issue in issues)
        {
            var card = new StackPanel { Spacing = 3 };
            if (issue.Record is not { } record)
            {
                card.Children.Add(new TextBlock
                {
                    Text = "손상된 파일 작업 기록: " + System.IO.Path.GetFileName(issue.JournalPath),
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                card.Children.Add(new TextBlock
                {
                    Text = "기록 파일을 읽을 수 없습니다. 대상 폴더에 일부 파일이나 .nkexplorer-*.partial 임시 항목이 남았는지 직접 확인하세요.\n기록: " + issue.JournalPath,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            else
            {
                string kind = record.Move ? "이동" : "복사";
                string started = record.StartedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                card.Children.Add(new TextBlock
                {
                    Text = $"{kind} 작업 · 시작 시각 {started} · 작업 프로세스 PID {record.ProcessId}",
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                card.Children.Add(new TextBlock
                {
                    Text = "원본:\n" + string.Join("\n", record.Sources),
                    TextWrapping = TextWrapping.Wrap
                });
                card.Children.Add(new TextBlock
                {
                    Text = "대상: " + record.Destination,
                    TextWrapping = TextWrapping.Wrap
                });
                if (record.Move)
                {
                    card.Children.Add(new TextBlock
                    {
                        Text = "이동은 원본이 이미 없을 수 있습니다. 대상을 확인하기 전에는 원본을 다시 만들지 마세요.",
                        TextWrapping = TextWrapping.Wrap,
                        Opacity = 0.8
                    });
                }
                if (issue.PartialItems.Count > 0)
                {
                    card.Children.Add(new TextBlock
                    {
                        Text = "대상 폴더에서 발견된 임시 항목(이 작업의 결과인지 확인 필요):\n" +
                            string.Join("\n", issue.PartialItems),
                        TextWrapping = TextWrapping.Wrap
                    });
                }
            }
            items.Children.Add(card);
            if (!ReferenceEquals(issue, issues[^1]))
                items.Children.Add(new Border { Height = 1, Background = Brushes.Gray, Opacity = 0.35 });
        }
        var scroll = new ScrollViewer
        {
            Content = items,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        Grid.SetRow(scroll, 1);
        layout.Children.Add(scroll);

        var ok = new Button { Content = "확인", MinWidth = 78, IsDefault = true };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        buttons.Children.Add(ok);
        Grid.SetRow(buttons, 2);
        layout.Children.Add(buttons);
        dialog.Content = layout;
        ok.Click += (_, _) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(owner);
    }

    /// <summary>Shows the standard About box with a button that opens the embedded third-party notices.</summary>
    public static async Task ShowAboutAsync(Window owner, string title, string message)
    {
        (Window dialog, Button ok, Button _) = BuildMessage(owner, title, message, warning: false, confirm: false);
        var notice = new Button { Content = "라이선스 고지", MinWidth = 96, Margin = new Thickness(0, 0, 8, 0) };
        if (ok.Parent is StackPanel buttons) buttons.Children.Insert(0, notice);
        notice.Click += (_, _) => _ = ShowTextAsync(dialog, "라이선스 고지", LoadThirdPartyNotices());
        await dialog.ShowDialog(owner);
    }

    internal static string LoadThirdPartyNotices()
    {
        try
        {
            Assembly assembly = typeof(Dialogs).Assembly;
            using Stream? stream = assembly.GetManifestResourceStream("NKExplorer.THIRD-PARTY-NOTICES.md")
                ?? OpenNoticesFallback(assembly);
            if (stream is null) return "라이선스 고지 문서를 찾을 수 없습니다.";
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException)
        {
            return "라이선스 고지 문서를 읽을 수 없습니다: " + exception.Message;
        }
    }

    private static Stream? OpenNoticesFallback(Assembly assembly)
    {
        string? name = assembly.GetManifestResourceNames().FirstOrDefault(resource =>
            resource.EndsWith("THIRD-PARTY-NOTICES.md", StringComparison.OrdinalIgnoreCase));
        return name is null ? null : assembly.GetManifestResourceStream(name);
    }

    private static async Task ShowTextAsync(Window owner, string title, string text)
    {
        var dialog = new Window
        {
            Title = title,
            Icon = owner.Icon,
            Width = 760,
            Height = 560,
            MinWidth = 520,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Margin = new Thickness(18, 16, 18, 14)
        };
        var viewer = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0)
        };
        var scroll = new ScrollViewer
        {
            Content = viewer,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        layout.Children.Add(scroll);
        var close = new Button
        {
            Content = "닫기",
            MinWidth = 78,
            IsDefault = true,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        close.Click += (_, _) => dialog.Close();
        Grid.SetRow(close, 1);
        layout.Children.Add(close);
        dialog.Content = layout;
        await dialog.ShowDialog(owner);
    }
}
