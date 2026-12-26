using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;
using Button = Avalonia.Controls.Button;
using CheckBox = Avalonia.Controls.CheckBox;
using TextBox = Avalonia.Controls.TextBox;
using Window = Avalonia.Controls.Window;

namespace NKExplorer.SmokeTests;

internal static class RenameDialogTests
{
    internal static async Task RunAsync(string sandbox)
    {
        var owner = new Window { Width = 600, Height = 400, ShowInTaskbar = false };
        try
        {
            owner.Show();

            (Window dialog, TextBox input, CheckBox include, Button ok, _) =
                Dialogs.BuildRenamePrompt(owner, "archive.tar.gz", false);
            Task<string?> result = dialog.ShowDialog<string?>(owner);
            Check(input.Text == "archive.tar" && include.IsVisible && include.IsChecked == false,
                "A file rename did not start with only the base name.");
            input.Text = "새 이름";
            ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(await result == "새 이름.gz", "The default rename did not preserve the extension.");

            (dialog, input, include, ok, _) = Dialogs.BuildRenamePrompt(owner, "영상.mp4", false);
            result = dialog.ShowDialog<string?>(owner);
            include.IsChecked = true;
            Check(input.Text == "영상.mp4", "Enabling extension editing did not show the full name.");
            input.Text = "새 영상.mkv";
            include.IsChecked = false;
            Check(input.Text == "새 영상", "Disabling extension editing did not hide the edited extension.");
            include.IsChecked = true;
            Check(input.Text == "새 영상.mkv", "Toggling extension editing lost an edited extension.");
            ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(await result == "새 영상.mkv", "An explicitly changed extension was not saved.");

            (dialog, input, include, ok, _) = Dialogs.BuildRenamePrompt(owner, ".gitignore", false);
            result = dialog.ShowDialog<string?>(owner);
            Check(input.Text == ".gitignore", "A dotfile name was mistaken for its extension.");
            input.Text = ".gitconfig";
            ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(await result == ".gitconfig", "A dotfile rename added an unwanted extension.");

            (dialog, input, include, ok, _) = Dialogs.BuildRenamePrompt(owner, "folder.name", true);
            result = dialog.ShowDialog<string?>(owner);
            Check(input.Text == "folder.name" && !include.IsVisible,
                "A dotted folder name was treated as a file with an extension.");
            input.Text = "folder.new";
            ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(await result == "folder.new", "The folder's full name was not editable.");

            (dialog, input, include, ok, _) = Dialogs.BuildRenamePrompt(owner, "name.txt", false);
            result = dialog.ShowDialog<string?>(owner);
            input.Text = "   ";
            ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(await result == "   ", "A blank base name was silently converted into an extension-only name.");

            await TestHighlightAsync(owner, sandbox);
        }
        finally
        {
            owner.Close();
        }
    }

    private static async Task TestHighlightAsync(Window owner, string sandbox)
    {
        string root = Path.Combine(sandbox, "rename-highlight");
        Directory.CreateDirectory(root);
        string renamed = Path.Combine(root, "renamed.txt");
        string previous = Path.Combine(root, "previous.txt");
        File.WriteAllText(renamed, "fixture");
        using var tab = new ExplorerTab(false, action => Dispatcher.UIThread.Post(action));
        owner.Content = tab.Preview;
        await tab.NavigateAsync(root);
        await Task.Delay(100);
        Dispatcher.UIThread.RunJobs();

        EntryPreview preview = tab.Preview.AllEntries.Single();
        TextBlock name = FindName(tab, "fileName");
        Check(!name.Classes.Contains("renameUndo"), "An unchanged file was colored as renamed.");
        tab.RememberRename(previous, renamed);
        Dispatcher.UIThread.RunJobs();
        Check(preview.CanUndoRename && name.Classes.Contains("renameUndo") && IsBlue(name),
            "An undoable rename did not display blue in details view.");

        tab.SetTileView(true);
        await Task.Delay(100);
        Dispatcher.UIThread.RunJobs();
        name = FindName(tab, "tileName");
        Check(name.Classes.Contains("renameUndo") && IsBlue(name), "An undoable rename did not display blue in tile view.");
        tab.SelectAll();
        Dispatcher.UIThread.RunJobs();
        Check(IsBlue(name), "Selecting a renamed tile hid the blue name.");
        tab.ForgetRename(renamed);
        Dispatcher.UIThread.RunJobs();
        Check(!name.Classes.Contains("renameUndo"), "The blue indicator remained after rename undo.");
        owner.Content = null;
    }

    private static TextBlock FindName(ExplorerTab tab, string nameClass) =>
        tab.Preview.GetVisualDescendants().OfType<TextBlock>().First(text => text.Classes.Contains(nameClass));

    private static bool IsBlue(TextBlock name) => name.Foreground is ISolidColorBrush { Color: var color } &&
        color.B > color.R && color.B > color.G;
}
