using System.Collections.ObjectModel;
using System.Security;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using NKExplorer.Core;
using NKExplorer.Diagnostics;

namespace NKExplorer.UI;

/// <summary>One immutable row in the archive-check result list.</summary>
public sealed class ArchiveIssueRow
{
    internal ArchiveIssueRow(ArchiveScanIssue issue)
    {
        StatusText = issue.Status == ArchiveInspectionStatus.SuspectedDamage ? "손상 의심" : "확인 불가";
        Path = issue.Path;
        Reason = issue.Reason;
        StatusBrush = new SolidColorBrush(Color.Parse(
            issue.Status == ArchiveInspectionStatus.SuspectedDamage ? "#D32F2F" : "#B26A00"));
    }

    public string StatusText { get; }
    public string Path { get; }
    public string Reason { get; }
    public IBrush StatusBrush { get; }
}

/// <summary>
/// Non-modal owner window for one recursive archive structure scan. The scan is
/// read-only and runs at most once per window; closing or cancelling requests
/// cancellation, and no control is updated after the window has closed.
/// </summary>
public partial class ArchiveCheckWindow : Window
{
    private readonly string folder;
    private readonly bool longPathsEnabled;
    private readonly ArchiveScanService service = new();
    private readonly ObservableCollection<ArchiveIssueRow> issues = [];
    private readonly TaskCompletionSource scanCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? cancellation;
    private ArchiveScanSummary? summary;
    private bool scanStarted;
    private bool scanning;
    private bool closed;

    public ArchiveCheckWindow() : this(string.Empty, true) { }

    internal ArchiveCheckWindow(string folder, bool longPathsEnabled)
    {
        this.folder = folder;
        this.longPathsEnabled = longPathsEnabled;
        InitializeComponent();
        FolderPathText.Text = folder;
        CurrentPathText.Text = folder;
        ToolTip.SetTip(CurrentPathText, folder);
        IssueList.ItemsSource = issues;
        ActionButton.IsEnabled = false;
        Opened += OnOpened;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    internal bool IsScanning => scanning;
    internal string Folder => folder;
    internal ArchiveScanSummary? Summary => summary;
    internal IReadOnlyList<ArchiveIssueRow> IssueRows => issues;
    internal string SummaryMessage => SummaryText.Text ?? string.Empty;
    internal string ButtonLabel => ActionButton.Content as string ?? string.Empty;
    internal string Footnote => NoteText.Text ?? string.Empty;
    internal Task ScanCompletion => scanCompletion.Task;

    private void OnOpened(object? sender, EventArgs e)
    {
        if (scanStarted) return;
        scanStarted = true;
        _ = RunScanAsync();
    }

    private async Task RunScanAsync()
    {
        if (closed) { scanCompletion.TrySetResult(); return; }
        DebugLog.Event("archive-check", $"Started folder={folder}, longPaths={longPathsEnabled}");
        var source = new CancellationTokenSource();
        cancellation = source;
        scanning = true;
        ActionButton.Content = "취소";
        ActionButton.IsEnabled = true;
        ScanProgress.IsVisible = true;
        ScanProgress.IsIndeterminate = true;
        SummaryText.Text = "검사 준비 중…";
        var progress = new Progress<ArchiveScanProgress>(OnProgress);
        try
        {
            ArchiveScanSummary result = await service.ScanAsync(folder, longPathsEnabled, progress, source.Token);
            DebugLog.Event("archive-check", $"Finished folder={folder}, cancelled={result.Cancelled}, checked={result.CheckedArchives}, damaged={result.SuspectedDamage}, inconclusive={result.Inconclusive}, inaccessible={result.InaccessibleDirectories}");
            if (DebugLog.IsEnabled)
                foreach (ArchiveScanIssue issue in result.Issues)
                    DebugLog.Event("archive-check", $"Issue path={issue.Path}, status={issue.Status}, reason={issue.Reason}");
            if (closed) return;
            summary = result;
            scanning = false;
            ShowResult(result);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            DebugLog.Event("archive-check", $"Cancelled folder={folder}.");
            if (closed) return;
            scanning = false;
            ShowCompletionControls();
            SummaryText.Text = "검사를 취소했습니다. 완료된 항목만 표시합니다.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            DebugLog.Exception("archive-check", $"Scan failed folder={folder}.", exception);
            if (closed) return;
            scanning = false;
            issues.Clear();
            ShowCompletionControls();
            SummaryText.Text = "검사를 완료하지 못했습니다: " + exception.Message;
        }
        finally
        {
            scanning = false;
            if (ReferenceEquals(cancellation, source)) cancellation = null;
            source.Dispose();
            scanCompletion.TrySetResult();
        }
    }

    private void OnProgress(ArchiveScanProgress progress)
    {
        if (closed || !scanning) return;
        CurrentPathText.Text = progress.CurrentPath;
        ToolTip.SetTip(CurrentPathText, progress.CurrentPath);
        SummaryText.Text = $"검사 중… 폴더 {progress.VisitedDirectories:N0}개 · 압축파일 {progress.CheckedArchives:N0}개" +
            $" · 구조 이상 없음 {progress.NoStructuralError:N0} · 손상 의심 {progress.SuspectedDamage:N0}" +
            $" · 확인 불가 {progress.Inconclusive:N0}";
    }

    private void ShowResult(ArchiveScanSummary result)
    {
        issues.Clear();
        foreach (ArchiveScanIssue issue in result.Issues)
            issues.Add(new ArchiveIssueRow(issue));
        ShowCompletionControls();
        CurrentPathText.Text = result.Cancelled ? "부분 결과" : folder;
        ToolTip.SetTip(CurrentPathText, CurrentPathText.Text);
        SummaryText.Text = ComposeSummary(result);
    }

    private void ShowCompletionControls()
    {
        ScanProgress.IsIndeterminate = false;
        ScanProgress.IsVisible = false;
        ActionButton.Content = "닫기";
        ActionButton.IsEnabled = true;
    }

    internal static string ComposeSummary(ArchiveScanSummary result)
    {
        if (result.Cancelled)
        {
            if (result.CheckedArchives == 0 && result.Issues.Count == 0)
                return "검사를 취소했습니다. 완료된 항목이 없습니다." +
                    (result.VisitedDirectories > 0 ? $" (방문한 폴더 {result.VisitedDirectories:N0}개)" : string.Empty);
            return "검사를 취소했습니다. 완료된 항목만 표시합니다.\n" +
                $"검사한 압축파일 {result.CheckedArchives:N0}개 · 구조 이상 없음 {result.NoStructuralError:N0}" +
                $" · 손상 의심 {result.SuspectedDamage:N0} · 확인 불가 {result.Inconclusive:N0}";
        }

        if (result.CheckedArchives == 0)
        {
            bool directoryProblem = result.InaccessibleDirectories > 0 || result.Issues.Any(issue => issue.IsDirectory);
            string text = directoryProblem ? "검사할 압축파일을 찾지 못했습니다." : "검사할 압축파일이 없습니다.";
            if (result.InaccessibleDirectories > 0)
                text += $" · 접근 불가 폴더 {result.InaccessibleDirectories:N0}개";
            if (result.SkippedReparsePoints > 0)
                text += $" · 건너뛴 재분석 지점 {result.SkippedReparsePoints:N0}개";
            return text;
        }

        string summary = $"검사한 압축파일 {result.CheckedArchives:N0}개 · 구조 이상 없음 {result.NoStructuralError:N0}" +
            $" · 손상 의심 {result.SuspectedDamage:N0} · 확인 불가 {result.Inconclusive:N0}";
        if (result.InaccessibleDirectories > 0)
            summary += $" · 접근 불가 폴더 {result.InaccessibleDirectories:N0}개";
        if (result.SkippedReparsePoints > 0)
            summary += $" · 건너뛴 재분석 지점 {result.SkippedReparsePoints:N0}개";
        return summary;
    }

    private void OnActionClick(object? sender, RoutedEventArgs e)
    {
        if (scanning) CancelScan();
        else Close();
    }

    /// <summary>Requests cancellation; safe to call repeatedly, from Closing, or from the owner's cleanup.</summary>
    internal void CancelScan()
    {
        if (!scanning) return;
        if (!closed)
        {
            ActionButton.Content = "취소 중…";
            ActionButton.IsEnabled = false;
        }
        try { cancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e) => CancelScan();

    private void OnClosed(object? sender, EventArgs e)
    {
        closed = true;
        if (scanning) CancelScan();
    }
}
