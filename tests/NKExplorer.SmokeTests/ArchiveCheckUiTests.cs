using System.Diagnostics;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NKExplorer.Configuration;
using NKExplorer.Core;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;
using Button = Avalonia.Controls.Button;
using ListBox = Avalonia.Controls.ListBox;
using ProgressBar = Avalonia.Controls.ProgressBar;

namespace NKExplorer.SmokeTests;

/// <summary>Archive check menu conditions and window lifecycle, run on the Avalonia UI thread.</summary>
internal static class ArchiveCheckUiTests
{
    internal static async Task RunAsync(string sandbox)
    {
        string root = Path.Combine(sandbox, "archive-check-ui");
        string menuRoot = Path.Combine(root, "menu");
        string targetFolder = Path.Combine(menuRoot, "TargetFolder");
        string otherFolder = Path.Combine(root, "other");
        string journalDirectory = Path.Combine(root, "transfers");
        Directory.CreateDirectory(targetFolder);
        Directory.CreateDirectory(otherFolder);
        string zipSource = Path.Combine(root, "clean-source.zip");
        ArchiveInspectionTests.CreateZip(zipSource, [("clean.txt", Encoding.UTF8.GetBytes("clean"))]);
        File.Copy(zipSource, Path.Combine(targetFolder, "target.zip"));
        File.Copy(zipSource, Path.Combine(otherFolder, "other.zip"));

        string storeDirectory = Path.Combine(root, "settings");
        Directory.CreateDirectory(storeDirectory);
        var store = new SettingsStore(storeDirectory);
        store.Save(new UserSettings { LastLocation = menuRoot });
        MainWindow? window = null;
        try
        {
            window = new MainWindow(null, store, null, journalDirectory);
            window.Show();
            await WaitUiAsync(() => window.ActiveTab?.CurrentPath == menuRoot, "The archive menu window did not open.");
            ExplorerTab tab = window.ActiveTab!;
            tab.SelectAll();
            Dispatcher.UIThread.RunJobs();
            IReadOnlyList<FileEntry> selected = tab.SelectedLiveEntries();
            Check(selected.Count == 1 && selected[0].IsDirectory && selected[0].Name == "TargetFolder",
                "The menu fixture did not select exactly one folder.");

            ShellContextAppCommand? command = window.BuildArchiveCheckCommand(tab, false, selected);
            Check(command is not null && command.Header == ContextMenuFavorites.ArchiveCheckLabel &&
                command.ShellVerb is null && command.Visible && command.IsEnabled,
                "A selected folder did not receive the default archive check command.");
            Check(window.BuildArchiveCheckCommand(tab, true, selected) is null,
                "The archive check command appeared on the background menu.");
            FileEntry fileEntry = new("file.txt", Path.Combine(menuRoot, "file.txt"), false, 1,
                DateTimeOffset.Now, FileAttributes.Normal);
            Check(window.BuildArchiveCheckCommand(tab, false, [fileEntry]) is null,
                "The archive check command appeared for a file.");
            Check(window.BuildArchiveCheckCommand(tab, false, [selected[0], selected[0]]) is null,
                "The archive check command appeared for multiple selected folders.");
            tab.Preview.ResetSelection();
            Dispatcher.UIThread.RunJobs();
            Check(window.BuildArchiveCheckCommand(tab, false, selected) is null,
                "The archive check command appeared without a selected folder.");

            // The clicked command must keep the captured folder even after the tab navigates elsewhere.
            tab.SelectAll();
            Dispatcher.UIThread.RunJobs();
            ShellContextAppCommand captured = window.BuildArchiveCheckCommand(tab, false, tab.SelectedLiveEntries())!;
            await tab.NavigateAsync(otherFolder);
            await WaitUiAsync(() => tab.CurrentPath == otherFolder, "The menu tab did not navigate away from the captured folder.");
            captured.Invoke();
            await WaitUiAsync(() => window.ArchiveCheckWindowForTests is not null, "The archive check window did not open.");
            ArchiveCheckWindow check = window.ArchiveCheckWindowForTests!;
            Check(string.Equals(check.Folder, targetFolder, StringComparison.OrdinalIgnoreCase),
                "The archive check command used the currently active path instead of its captured folder.");
            await check.ScanCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            Dispatcher.UIThread.RunJobs();
            Check(check.Summary is { Cancelled: false, CheckedArchives: 1, NoStructuralError: 1, SuspectedDamage: 0, Inconclusive: 0 },
                "The captured folder scan did not finish with one clean archive.");
            Check(check.ButtonLabel == "닫기" && check.SummaryMessage.Contains("구조 이상 없음 1", StringComparison.Ordinal),
                "The completed archive check window did not show its result and Close button.");
            Check(check.Footnote == "압축을 해제하거나 본문 CRC를 검사하지 않습니다.",
                "The archive check window lost or repeated its scope note.");
            ListBox? issueList = check.FindControl<ListBox>("IssueList");
            Check(issueList is not null && issueList.Items.Count == check.IssueRows.Count,
                "The archive check results were not placed in the ListBox.");
            ProgressBar? progress = check.FindControl<ProgressBar>("ScanProgress");
            Check(progress is not null && !progress.IsVisible,
                "The indeterminate progress bar remained visible after completion.");
            check.Close();
            await WaitUiAsync(() => window.ArchiveCheckWindowForTests is null, "Closing the check window did not clear it.");

            // A slow folder lets us verify single-window activation, cancellation and replacement.
            string slowFolder = Path.Combine(root, "slow");
            Directory.CreateDirectory(slowFolder);
            const int itemCount = 2500;
            for (int index = 0; index < itemCount; index++)
                File.Copy(zipSource, Path.Combine(slowFolder, $"item-{index:D4}.zip"));
            await window.ShowArchiveCheckAsync(slowFolder);
            ArchiveCheckWindow first = window.ArchiveCheckWindowForTests!;
            await WaitUiAsync(() => first.IsScanning, "The slow archive check did not start.");
            await window.ShowArchiveCheckAsync(otherFolder);
            Check(ReferenceEquals(window.ArchiveCheckWindowForTests, first) && first.IsScanning,
                "Running the archive check again opened a second window instead of activating the existing one.");

            Button action = first.FindControl<Button>("ActionButton")!;
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(first.ButtonLabel == "취소 중…" || !first.IsScanning,
                "Pressing Cancel did not enter the cancelling state.");
            await first.ScanCompletion.WaitAsync(TimeSpan.FromSeconds(30));
            Dispatcher.UIThread.RunJobs();
            Check(first.Summary is { Cancelled: true } cancelledSummary &&
                cancelledSummary.CheckedArchives == cancelledSummary.NoStructuralError + cancelledSummary.SuspectedDamage +
                    cancelledSummary.Inconclusive &&
                cancelledSummary.Issues.Count == cancelledSummary.SuspectedDamage + cancelledSummary.Inconclusive,
                "Cancelling the scan window did not leave a consistent partial summary.");
            Check(first.Summary!.CheckedArchives < itemCount && first.ButtonLabel == "닫기" && first.IsScanning == false &&
                first.SummaryMessage.Contains("취소", StringComparison.Ordinal),
                $"Cancel left the window or its partial result inconsistent: checked={first.Summary!.CheckedArchives}, " +
                $"button={first.ButtonLabel}, scanning={first.IsScanning}, text={first.SummaryMessage}");

            await window.ShowArchiveCheckAsync(otherFolder);
            ArchiveCheckWindow second = window.ArchiveCheckWindowForTests!;
            Check(!ReferenceEquals(second, first) && second.Folder.EndsWith("other", StringComparison.OrdinalIgnoreCase),
                "A new check command did not replace the completed archive check window.");
            await second.ScanCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            Dispatcher.UIThread.RunJobs();
            Check(second.Summary is { Cancelled: false, CheckedArchives: 1, NoStructuralError: 1 },
                "The replacement scan window did not scan its own folder.");
            second.Close();
            await WaitUiAsync(() => window.ArchiveCheckWindowForTests is null, "Closing the replacement window did not clear it.");

            // Closing a window mid-scan cancels it; the next request waits for cleanup before opening.
            window.ShowArchiveCheck(slowFolder);
            await WaitUiAsync(() => window.ArchiveCheckWindowForTests is { IsScanning: true },
                "The close-race archive check did not start.");
            ArchiveCheckWindow third = window.ArchiveCheckWindowForTests!;
            third.Close();
            await window.ShowArchiveCheckAsync(otherFolder);
            ArchiveCheckWindow fourth = window.ArchiveCheckWindowForTests!;
            Check(!ReferenceEquals(fourth, third) && fourth.Folder.EndsWith("other", StringComparison.OrdinalIgnoreCase) &&
                !third.IsScanning,
                "A new scan overlapped a closed window's cancellation cleanup or reused the old window.");
            await fourth.ScanCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            Dispatcher.UIThread.RunJobs();
            Check(fourth.Summary is { Cancelled: false, CheckedArchives: 1, NoStructuralError: 1 },
                "The scan opened after cancellation cleanup did not complete cleanly.");
            fourth.Close();
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            try
            {
                if (window?.ArchiveCheckWindowForTests is { } pending)
                {
                    pending.CancelScan();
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
