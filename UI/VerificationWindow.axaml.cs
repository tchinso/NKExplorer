using System.Collections.ObjectModel;
using System.Security;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using NKExplorer.Core;
using NKExplorer.Diagnostics;

namespace NKExplorer.UI;

/// <summary>One immutable row in the verification mismatch list.</summary>
public sealed class VerificationMismatchRow
{
    internal VerificationMismatchRow(VerificationMismatch mismatch)
    {
        StatusText = mismatch.Kind switch
        {
            VerificationMismatchKind.Size => "크기 다름",
            VerificationMismatchKind.NKHash => "NKHash 다름",
            VerificationMismatchKind.MissingInTarget => "대상에 없음",
            VerificationMismatchKind.MissingInSource => "원본에 없음",
            _ => "확인 불가"
        };
        Path = mismatch.RelativePath;
        Reason = mismatch.Reason;
        StatusBrush = new SolidColorBrush(Color.Parse(mismatch.Kind == VerificationMismatchKind.Error
            ? "#B26A00" : "#D32F2F"));
    }

    public string StatusText { get; }
    public string Path { get; }
    public string Reason { get; }
    public IBrush StatusBrush { get; }
}

/// <summary>
/// Non-modal owner window that compares one captured file or folder pair. The
/// comparison is read-only and runs once per window; closing or cancelling
/// requests cancellation and no control is updated after the window has closed.
/// </summary>
public partial class VerificationWindow : Window
{
    private readonly string source;
    private readonly string target;
    private readonly bool isDirectory;
    private readonly bool longPathsEnabled;
    private readonly VerificationService service = new();
    private readonly ObservableCollection<VerificationMismatchRow> mismatches = [];
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? cancellation;
    private VerificationResult? result;
    private bool checkStarted;
    private bool checking;
    private bool closed;

    public VerificationWindow() : this(string.Empty, string.Empty, false, true) { }

    internal VerificationWindow(string source, string target, bool isDirectory, bool longPathsEnabled)
    {
        this.source = source;
        this.target = target;
        this.isDirectory = isDirectory;
        this.longPathsEnabled = longPathsEnabled;
        InitializeComponent();
        Title = isDirectory ? "폴더 검증" : "파일 검증";
        SourcePathText.Text = source;
        TargetPathText.Text = target;
        ToolTip.SetTip(SourcePathText, source);
        ToolTip.SetTip(TargetPathText, target);
        CurrentPathText.Text = string.Empty;
        MismatchList.ItemsSource = mismatches;
        ActionButton.IsEnabled = false;
        Opened += OnOpened;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    internal bool IsChecking => checking;
    internal string Source => source;
    internal string Target => target;
    internal bool IsDirectory => isDirectory;
    internal VerificationResult? Result => result;
    internal IReadOnlyList<VerificationMismatchRow> MismatchRows => mismatches;
    internal string SummaryMessage => SummaryText.Text ?? string.Empty;
    internal string ButtonLabel => ActionButton.Content as string ?? string.Empty;
    internal string Footnote => NoteText.Text ?? string.Empty;
    internal Task Completion => completion.Task;

    private void OnOpened(object? sender, EventArgs e)
    {
        if (checkStarted) return;
        checkStarted = true;
        _ = RunCheckAsync();
    }

    private async Task RunCheckAsync()
    {
        if (closed) { completion.TrySetResult(); return; }
        DebugLog.Event("verification", $"Started source={source}, target={target}, directory={isDirectory}, longPaths={longPathsEnabled}");
        var sourceCts = new CancellationTokenSource();
        cancellation = sourceCts;
        checking = true;
        ActionButton.Content = "취소";
        ActionButton.IsEnabled = true;
        CheckProgress.IsVisible = true;
        CheckProgress.IsIndeterminate = true;
        SummaryText.Text = "검사 준비 중…";
        var progress = new Progress<VerificationProgress>(OnProgress);
        try
        {
            VerificationResult outcome = await service.VerifyAsync(source, target, isDirectory,
                longPathsEnabled, progress, sourceCts.Token);
            DebugLog.Event("verification", $"Finished source={source}, target={target}, cancelled={outcome.Cancelled}, matched={outcome.Matched}, compared={outcome.ComparedFiles}, errors={outcome.ErrorMismatches}, message={outcome.ErrorMessage}");
            if (DebugLog.IsEnabled)
                foreach (VerificationMismatch mismatch in outcome.Mismatches)
                    DebugLog.Event("verification", $"Mismatch path={mismatch.RelativePath}, kind={mismatch.Kind}, reason={mismatch.Reason}");
            if (closed) return;
            result = outcome;
            checking = false;
            ShowResult(outcome);
        }
        catch (OperationCanceledException) when (sourceCts.IsCancellationRequested)
        {
            DebugLog.Event("verification", $"Cancelled source={source}, target={target}.");
            if (closed) return;
            checking = false;
            ShowCompletionControls();
            SummaryText.Text = "검사를 취소했습니다.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            DebugLog.Exception("verification", $"Verification failed source={source}, target={target}.", exception);
            if (closed) return;
            checking = false;
            mismatches.Clear();
            ShowCompletionControls();
            SummaryText.Text = "검사를 완료하지 못했습니다: " + exception.Message;
        }
        finally
        {
            checking = false;
            if (ReferenceEquals(cancellation, sourceCts)) cancellation = null;
            sourceCts.Dispose();
            completion.TrySetResult();
        }
    }

    private void OnProgress(VerificationProgress progress)
    {
        if (closed || !checking) return;
        CurrentPathText.Text = progress.CurrentPath;
        ToolTip.SetTip(CurrentPathText, progress.CurrentPath);
        SummaryText.Text = $"검사 중… 파일 {progress.ComparedFiles:N0}개 · 일치 {progress.MatchedFiles:N0}개" +
            $" · NKHash 검사 {progress.HashChecks:N0}개 · 불일치 {progress.MismatchCount:N0}개";
    }

    private void ShowResult(VerificationResult outcome)
    {
        mismatches.Clear();
        foreach (VerificationMismatch mismatch in outcome.Mismatches)
            mismatches.Add(new VerificationMismatchRow(mismatch));
        ShowCompletionControls();
        CurrentPathText.Text = outcome.Cancelled ? "부분 결과" : (outcome.Mismatches.Count > 0 ? "불일치 목록" : "일치");
        ToolTip.SetTip(CurrentPathText, CurrentPathText.Text);
        SummaryText.Text = ComposeSummary(outcome);
    }

    private void ShowCompletionControls()
    {
        CheckProgress.IsIndeterminate = false;
        CheckProgress.IsVisible = false;
        ActionButton.Content = "닫기";
        ActionButton.IsEnabled = true;
    }

    internal static string ComposeSummary(VerificationResult outcome)
    {
        if (outcome.Cancelled)
        {
            if (outcome.ComparedFiles == 0 && outcome.Mismatches.Count == 0)
                return "검사를 취소했습니다. 완료된 항목이 없습니다.";
            return "검사를 취소했습니다. 완료된 항목만 표시합니다.\n" + ComposeCounts(outcome);
        }
        if (outcome.ErrorMessage is not null)
            return "검사를 완료하지 못했습니다: " + outcome.ErrorMessage;
        if (outcome.Matched)
        {
            string matched = outcome.IsDirectory
                ? $"일치합니다. 비교한 파일 {outcome.ComparedFiles:N0}개 · NKHash 검사 {outcome.HashChecks:N0}개"
                : "일치합니다.";
            return AppendLimitations(matched, outcome);
        }
        return "일치하지 않습니다.\n" + ComposeCounts(outcome);
    }

    private static string ComposeCounts(VerificationResult outcome)
    {
        string text = $"비교한 파일 {outcome.ComparedFiles:N0}개 · 일치 {outcome.MatchedFiles:N0}개" +
            $" · 크기 다름 {outcome.SizeMismatches:N0}개 · NKHash 다름 {outcome.HashMismatches:N0}개" +
            $" · 한쪽에만 있음 {outcome.MissingMismatches:N0}개";
        if (outcome.ErrorMismatches > 0)
            text += $" · 확인 불가 {outcome.ErrorMismatches:N0}개";
        if (outcome.HashChecks > 0)
            text += $" · NKHash 검사 {outcome.HashChecks:N0}개";
        return AppendLimitations(text, outcome);
    }

    private static string AppendLimitations(string text, VerificationResult outcome)
    {
        if (outcome.InaccessibleDirectories > 0)
            text += $" · 접근 불가 폴더 {outcome.InaccessibleDirectories:N0}개";
        if (outcome.SkippedReparsePoints > 0)
            text += $" · 건너뛴 재분석 지점 {outcome.SkippedReparsePoints:N0}개";
        return text;
    }

    private void OnActionClick(object? sender, RoutedEventArgs e)
    {
        if (checking) CancelCheck();
        else Close();
    }

    /// <summary>Requests cancellation; safe to call repeatedly, from Closing, or from the owner's cleanup.</summary>
    internal void CancelCheck()
    {
        if (!checking) return;
        if (!closed)
        {
            ActionButton.Content = "취소 중…";
            ActionButton.IsEnabled = false;
        }
        try { cancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e) => CancelCheck();

    private void OnClosed(object? sender, EventArgs e)
    {
        closed = true;
        if (checking) CancelCheck();
    }
}
