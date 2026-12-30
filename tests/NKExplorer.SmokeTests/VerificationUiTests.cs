using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using NKExplorer.Configuration;
using NKExplorer.Core;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;
using ListBox = Avalonia.Controls.ListBox;
using ProgressBar = Avalonia.Controls.ProgressBar;

namespace NKExplorer.SmokeTests;

/// <summary>Verification submenu composition and result-window behavior on the Avalonia UI thread.</summary>
internal static class VerificationUiTests
{
    internal static async Task RunAsync(string sandbox)
    {
        string root = Path.Combine(sandbox, "verification-ui");
        string fileDirectory = Path.Combine(root, "files");
        string targetDirectory = Path.Combine(root, "target");
        string folderMenu = Path.Combine(root, "folder-menu");
        string targetFolder = Path.Combine(folderMenu, "TargetFolder");
        string journalDirectory = Path.Combine(root, "transfers");
        Directory.CreateDirectory(fileDirectory);
        Directory.CreateDirectory(targetDirectory);
        Directory.CreateDirectory(targetFolder);
        string source = Path.Combine(fileDirectory, "source.bin");
        string target = Path.Combine(targetDirectory, "target.bin");
        byte[] content = Enumerable.Range(0, 64 * 1024).Select(index => (byte)(index * 31 + 7)).ToArray();
        File.WriteAllBytes(source, content);
        byte[] changed = (byte[])content.Clone();
        changed[64] ^= 0xFF;
        File.WriteAllBytes(target, changed);

        string left = Path.Combine(root, "left");
        string right = Path.Combine(root, "right");
        Directory.CreateDirectory(Path.Combine(left, "sub"));
        Directory.CreateDirectory(Path.Combine(right, "sub"));
        File.WriteAllBytes(Path.Combine(left, "sub", "same.txt"), "same"u8.ToArray());
        File.WriteAllBytes(Path.Combine(right, "sub", "same.txt"), "same"u8.ToArray());
        File.WriteAllBytes(Path.Combine(left, "size.txt"), "12345"u8.ToArray());
        File.WriteAllBytes(Path.Combine(right, "size.txt"), "123456"u8.ToArray());
        File.WriteAllBytes(Path.Combine(left, "hash.bin"), content);
        File.WriteAllBytes(Path.Combine(right, "hash.bin"), changed);

        string storeDirectory = Path.Combine(root, "settings");
        Directory.CreateDirectory(storeDirectory);
        var store = new SettingsStore(storeDirectory);
        store.Save(new UserSettings { LastLocation = fileDirectory });
        MainWindow? window = null;
        try
        {
            window = new MainWindow(null, store, null, journalDirectory);
            window.Show();
            await WaitUiAsync(() => window.ActiveTab?.CurrentPath == fileDirectory,
                "The verification menu window did not open.");
            ExplorerTab tab = window.ActiveTab!;
            tab.SelectAll();
            Dispatcher.UIThread.RunJobs();
            IReadOnlyList<FileEntry> selectedFiles = tab.SelectedLiveEntries();
            Check(selectedFiles.Count == 1 && !selectedFiles[0].IsDirectory,
                "The file verification fixture did not select one file.");
            // Exactly one selected file is required for the verification submenu.
            FileEntry oneFile = selectedFiles[0];
            ShellContextAppCommand? fileCommand = window.BuildVerificationCommand(tab, false, selectedFiles);
            Check(fileCommand is not null && fileCommand.Header == ContextMenuFavorites.VerifyLabel &&
                fileCommand.Tag == ContextMenuFavorites.VerifyId && fileCommand.Visible && fileCommand.IsEnabled &&
                fileCommand.Children is { Count: 1 } &&
                fileCommand.Children[0].Header == ContextMenuFavorites.VerifyFileLabel &&
                fileCommand.Children[0].Tag == ContextMenuFavorites.VerifyFileId &&
                fileCommand.Children[0].ShellVerb is null && fileCommand.Children[0].Visible,
                "A selected file did not receive the single-item verification submenu.");
            Check(window.BuildVerificationCommand(tab, true, [oneFile]) is null,
                "The verification submenu appeared on the background menu.");
            Check(window.BuildVerificationCommand(tab, false, [oneFile, oneFile]) is null,
                "The verification submenu appeared for multiple selected files.");

            await tab.NavigateAsync(folderMenu);
            await WaitUiAsync(() => tab.CurrentPath == folderMenu, "The menu tab did not navigate to the folder fixture.");
            tab.SelectAll();
            Dispatcher.UIThread.RunJobs();
            IReadOnlyList<FileEntry> selectedFolders = tab.SelectedLiveEntries();
            Check(selectedFolders.Count == 1 && selectedFolders[0].IsDirectory && selectedFolders[0].Name == "TargetFolder",
                "The folder verification fixture did not select exactly one folder.");
            ShellContextAppCommand? folderCommand = window.BuildVerificationCommand(tab, false, selectedFolders);
            Check(folderCommand is not null && folderCommand.Header == ContextMenuFavorites.VerifyLabel &&
                folderCommand.Tag == ContextMenuFavorites.VerifyId && folderCommand.Visible && folderCommand.IsEnabled &&
                folderCommand.Children is { Count: 2 } &&
                folderCommand.Children[0].Header == ContextMenuFavorites.VerifyFolderLabel &&
                folderCommand.Children[0].Tag == ContextMenuFavorites.VerifyFolderId &&
                folderCommand.Children[1].Header == ContextMenuFavorites.ArchiveCheckLabel &&
                folderCommand.Children[1].Tag == ContextMenuFavorites.ArchiveCheckId,
                "A selected folder did not receive the folder-check-then-archive verification submenu.");
            FileEntry fileEntry = new("file.txt", Path.Combine(folderMenu, "file.txt"), false, 1,
                DateTimeOffset.Now, FileAttributes.Normal);
            Check(window.BuildVerificationCommand(tab, false, [fileEntry]) is not null &&
                window.BuildVerificationCommand(tab, false, [fileEntry])!.Children is { Count: 1 },
                "A file entry did not receive only the file verification child.");
            tab.Preview.ResetSelection();
            Dispatcher.UIThread.RunJobs();
            Check(window.BuildVerificationCommand(tab, false, selectedFolders) is null,
                "The verification submenu appeared without a selected entry.");

            // Directly open the result window for a same-size NKHash mismatch.
            await window.ShowVerificationAsync(source, target, false);
            await WaitUiAsync(() => window.VerificationWindowForTests is not null, "The file verification window did not open.");
            VerificationWindow check = window.VerificationWindowForTests!;
            await check.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            Dispatcher.UIThread.RunJobs();
            Check(check.Result is { Matched: false, IsDirectory: false, HashChecks: 1, HashMismatches: 1 },
                "The file verification window did not report the NKHash mismatch.");
            Check(check.SummaryMessage.Contains("일치하지 않습니다", StringComparison.Ordinal) &&
                check.ButtonLabel == "닫기" && check.MismatchRows.Count == 1 &&
                check.MismatchRows[0].StatusText == "NKHash 다름" &&
                check.MismatchRows[0].Path == "source.bin",
                "The file verification result text, button, or mismatch row was wrong.");
            Check(check.Footnote.Contains("수정한 날짜는 사용하지 않습니다", StringComparison.Ordinal) &&
                check.Footnote.Contains("0.5 GiB", StringComparison.Ordinal),
                "The verification footnote did not describe the size/hash rules.");
            ListBox? mismatchList = check.FindControl<ListBox>("MismatchList");
            Check(mismatchList is not null && mismatchList.Items.Count == 1,
                "The verification mismatches were not placed in the ListBox.");
            ProgressBar? progressBar = check.FindControl<ProgressBar>("CheckProgress");
            Check(progressBar is not null && !progressBar.IsVisible,
                "The verification progress bar remained visible after completion.");
            check.Close();
            await WaitUiAsync(() => window.VerificationWindowForTests is null, "Closing the verification window did not clear it.");

            // Folder comparison reports both a size difference and an NKHash difference.
            await window.ShowVerificationAsync(left, right, true);
            await WaitUiAsync(() => window.VerificationWindowForTests is not null, "The folder verification window did not open.");
            VerificationWindow folderCheck = window.VerificationWindowForTests!;
            await folderCheck.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            Dispatcher.UIThread.RunJobs();
            Check(folderCheck.Result is { Matched: false, IsDirectory: true, ComparedFiles: 3, MatchedFiles: 1,
                    SizeMismatches: 1, HashMismatches: 1, MissingMismatches: 0, HashChecks: 2 },
                "The folder verification window did not report the expected mismatch counts.");
            Check(folderCheck.MismatchRows.Count == 2 &&
                folderCheck.MismatchRows.Any(row => row.Path == "size.txt" && row.StatusText == "크기 다름") &&
                folderCheck.MismatchRows.Any(row => row.Path == "hash.bin" && row.StatusText == "NKHash 다름") &&
                folderCheck.SummaryMessage.Contains("크기 다름 1", StringComparison.Ordinal) &&
                folderCheck.SummaryMessage.Contains("NKHash 다름 1", StringComparison.Ordinal),
                "The folder verification list did not show the size and NKHash mismatches.");
            folderCheck.Close();
            await WaitUiAsync(() => window.VerificationWindowForTests is null, "Closing the folder verification window did not clear it.");

            // An identical folder closes with a matched summary and an empty list.
            await window.ShowVerificationAsync(left, left, true);
            await WaitUiAsync(() => window.VerificationWindowForTests is not null, "The identical folder verification window did not open.");
            VerificationWindow matchCheck = window.VerificationWindowForTests!;
            await matchCheck.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            Dispatcher.UIThread.RunJobs();
            Check(matchCheck.Result is { Matched: true } && matchCheck.MismatchRows.Count == 0 &&
                matchCheck.SummaryMessage.Contains("일치합니다", StringComparison.Ordinal),
                "An identical folder did not finish as a match.");
            matchCheck.Close();
            await WaitUiAsync(() => window.VerificationWindowForTests is null, "Closing the matched verification window did not clear it.");

            // The prompt builds the expected title and target controls for both kinds.
            VerificationPrompt.PromptControls filePrompt = VerificationPrompt.Build(window, source, false);
            Check(filePrompt.Dialog.Title == "파일 검증" && filePrompt.SourcePath == source &&
                filePrompt.TargetBox.Name == "TargetPathBox" && filePrompt.CheckButton.Content is "검사" &&
                filePrompt.CancelButton.Content is "취소",
                "The file verification prompt did not build its small target selection controls.");
            VerificationPrompt.PromptControls folderPrompt = VerificationPrompt.Build(window, left, true);
            Check(folderPrompt.Dialog.Title == "폴더 검증" && folderPrompt.SourcePath == left,
                "The folder verification prompt did not build its small target selection controls.");
        }
        finally
        {
            try
            {
                if (window?.VerificationWindowForTests is { } pending)
                {
                    pending.CancelCheck();
                    pending.Close();
                }
                window?.Close();
            }
            catch (Exception)
            {
            }
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task WaitUiAsync(Func<bool> condition, string message)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(20) && !condition())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
        Check(condition(), message);
    }
}
