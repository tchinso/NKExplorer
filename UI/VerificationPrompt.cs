using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using NKExplorer.Core;

namespace NKExplorer.UI;

/// <summary>Small prompt that selects the counterpart file or folder to verify.</summary>
internal static class VerificationPrompt
{
    internal sealed record PromptControls(Window Dialog, TextBox TargetBox, Button BrowseButton,
        Button CheckButton, Button CancelButton, TextBlock ErrorText, string SourcePath, bool IsDirectory);

    internal static async Task<string?> ShowAsync(Window owner, string sourcePath, bool isDirectory)
    {
        PromptControls controls = Build(owner, sourcePath, isDirectory);
        controls.Dialog.Opened += (_, _) =>
        {
            controls.TargetBox.Focus();
            controls.TargetBox.SelectAll();
        };
        string? result = await controls.Dialog.ShowDialog<string?>(owner);
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    internal static PromptControls Build(Window owner, string sourcePath, bool isDirectory)
    {
        string title = isDirectory ? "폴더 검증" : "파일 검증";
        var dialog = new Window
        {
            Title = title,
            Icon = owner.Icon,
            Width = 580,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            ShowInTaskbar = false
        };
        var layout = new StackPanel { Margin = new Thickness(20, 18, 20, 16), Spacing = 8 };
        layout.Children.Add(new TextBlock { Text = isDirectory ? "원본 폴더" : "원본 파일", Classes = { "hint" } });
        layout.Children.Add(new TextBlock { Text = sourcePath, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        layout.Children.Add(new TextBlock
        {
            Text = isDirectory ? "비교할 폴더를 선택하거나 경로를 입력하세요." : "비교할 파일을 선택하거나 경로를 입력하세요.",
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        var targetBox = new TextBox
        {
            Name = "TargetPathBox",
            PlaceholderText = isDirectory ? "비교할 폴더 경로" : "비교할 파일 경로",
            AcceptsReturn = false
        };
        var browse = new Button { Name = "BrowseButton", Content = "찾아보기…", MinWidth = 96 };
        var pathRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        pathRow.Children.Add(targetBox);
        Grid.SetColumn(browse, 1);
        browse.Margin = new Thickness(8, 0, 0, 0);
        pathRow.Children.Add(browse);
        layout.Children.Add(pathRow);
        var error = new TextBlock
        {
            Name = "ErrorText",
            Foreground = new SolidColorBrush(Color.Parse("#D32F2F")),
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };
        layout.Children.Add(error);
        void ValidateAndClose()
        {
            error.IsVisible = false;
            if (!TryResolveTarget(sourcePath, isDirectory, targetBox.Text, out string normalized, out string message))
            {
                ShowError(message);
                return;
            }
            targetBox.Text = normalized;
            dialog.Close(normalized);
        }
        void ShowError(string message)
        {
            error.Text = message;
            error.IsVisible = true;
        }
        var check = new Button { Name = "CheckButton", Content = "검사", MinWidth = 82, IsDefault = true };
        var cancel = new Button { Name = "CancelButton", Content = "취소", MinWidth = 82, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0)
        };
        buttons.Children.Add(check);
        buttons.Children.Add(cancel);
        layout.Children.Add(buttons);
        dialog.Content = layout;

        check.Click += (_, _) => ValidateAndClose();
        cancel.Click += (_, _) => dialog.Close();
        targetBox.KeyDown += (_, args) =>
        {
            if (args.Key == Avalonia.Input.Key.Enter)
            {
                args.Handled = true;
                ValidateAndClose();
            }
        };
        browse.Click += async (_, _) =>
        {
            browse.IsEnabled = false;
            error.IsVisible = false;
            try
            {
                IStorageProvider storage = owner.StorageProvider;
                if (isDirectory)
                {
                    IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
                    {
                        Title = "비교할 폴더 선택",
                        AllowMultiple = false
                    });
                    if (folders.Count > 0 && LocalPathOf(folders[0]) is { } folderPath) targetBox.Text = folderPath;
                }
                else
                {
                    IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                    {
                        Title = "비교할 파일 선택",
                        AllowMultiple = false
                    });
                    if (files.Count > 0 && LocalPathOf(files[0]) is { } filePath) targetBox.Text = filePath;
                }
            }
            catch (Exception exception)
            {
                ShowError("선택 창을 열 수 없습니다: " + exception.Message);
            }
            finally
            {
                browse.IsEnabled = true;
            }
        };
        return new PromptControls(dialog, targetBox, browse, check, cancel, error, sourcePath, isDirectory);
    }

    /// <summary>Resolves and validates the counterpart path relative to the source item's folder.</summary>
    internal static bool TryResolveTarget(string sourcePath, bool isDirectory, string? input,
        out string normalized, out string errorMessage)
    {
        normalized = string.Empty;
        errorMessage = string.Empty;
        string text = (input ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            errorMessage = "비교할 경로를 입력하세요.";
            return false;
        }
        string? baseDirectory = null;
        try { baseDirectory = Path.GetDirectoryName(sourcePath); }
        catch (ArgumentException) { }
        try
        {
            normalized = PathPolicy.Normalize(text, baseDirectory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            errorMessage = "경로가 올바르지 않습니다: " + exception.Message;
            return false;
        }
        if (isDirectory)
        {
            if (File.Exists(normalized) && !Directory.Exists(normalized))
            {
                errorMessage = "폴더를 선택해야 합니다.";
                return false;
            }
            if (!Directory.Exists(normalized))
            {
                errorMessage = "존재하지 않는 폴더입니다.";
                return false;
            }
        }
        else
        {
            if (Directory.Exists(normalized))
            {
                errorMessage = "파일을 선택해야 합니다.";
                return false;
            }
            if (!File.Exists(normalized))
            {
                errorMessage = "존재하지 않는 파일입니다.";
                return false;
            }
        }
        return true;
    }

    private static string? LocalPathOf(IStorageItem item)
    {
        try
        {
            if (item.TryGetLocalPath() is { Length: > 0 } local) return local;
        }
        catch (Exception)
        {
        }
        try
        {
            return item.Path.LocalPath;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
