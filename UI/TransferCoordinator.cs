using NKExplorer.FileOperations;

namespace NKExplorer.UI;

internal enum CloseRequestResult
{
    CloseNow,
    KeepOpen,
    Scheduled,
    WaitingForConfirmation,
    BlockedByNonSuccess
}

/// <summary>
/// Window-wide state for copy and move jobs: counts active work, serializes the
/// close confirmation and schedules the real close after the last job's UI
/// cleanup has completed. The transfer runner and confirmation are injectable
/// so the state machine can be exercised without shell operations or dialogs.
/// </summary>
internal sealed class TransferCoordinator
{
    private readonly Func<TransferRequest, Task<TransferResult>> executor;
    private readonly Func<Task<bool>> confirmClose;
    private readonly Action closeWindow;
    private int activeCount;
    private bool closeConfirmationRunning;
    private bool closeScheduled;
    private long outcomeVersion;

    public TransferCoordinator(Func<TransferRequest, Task<TransferResult>> executor,
        Func<Task<bool>> confirmClose, Action closeWindow)
    {
        this.executor = executor ?? throw new ArgumentNullException(nameof(executor));
        this.confirmClose = confirmClose ?? throw new ArgumentNullException(nameof(confirmClose));
        this.closeWindow = closeWindow ?? throw new ArgumentNullException(nameof(closeWindow));
    }

    public int ActiveCount => activeCount;
    public bool IsBusy => activeCount > 0;
    public bool CloseScheduled => closeScheduled;
    public bool IsConfirmingClose => closeConfirmationRunning;

    public event Action? StateChanged;

    /// <summary>Registers one UI transfer before its first await. Returns false once closing is scheduled.</summary>
    public bool TryBegin()
    {
        if (closeScheduled) return false;
        activeCount++;
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>Releases a registration. Ending the last job may invoke the scheduled close.</summary>
    public void End()
    {
        if (activeCount <= 0) throw new InvalidOperationException("등록된 파일 작업이 없습니다.");
        activeCount--;
        bool closeNow = false;
        if (activeCount == 0 && closeScheduled)
        {
            closeScheduled = false;
            closeNow = true;
        }
        StateChanged?.Invoke();
        if (closeNow) closeWindow();
    }

    /// <summary>Records a failure, cancellation or unknown result and cancels any scheduled close.</summary>
    public void NoteNonSuccess()
    {
        outcomeVersion++;
        closeScheduled = false;
        StateChanged?.Invoke();
    }

    /// <summary>Runs an injected transfer with automatic registration for coordinator tests.</summary>
    public async Task<TransferResult> RunAsync(TransferRequest request)
    {
        if (!TryBegin())
            return new TransferResult(TransferOutcome.Rejected,
                "작업을 마치고 창을 닫는 중입니다. 새 파일 작업을 시작할 수 없습니다.");
        try
        {
            return await executor(request);
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// Called only after the closing event was cancelled synchronously. Concurrent
    /// requests share the single confirmation. A job that finishes while the dialog
    /// is open is observed when the answer arrives; a non-success result observed
    /// during that wait blocks the automatic close.
    /// </summary>
    public async Task<CloseRequestResult> RequestCloseAsync()
    {
        if (closeScheduled) return CloseRequestResult.Scheduled;
        if (closeConfirmationRunning) return CloseRequestResult.WaitingForConfirmation;
        if (!IsBusy) return CloseRequestResult.CloseNow;

        long version = outcomeVersion;
        closeConfirmationRunning = true;
        StateChanged?.Invoke();
        bool confirmed;
        try
        {
            confirmed = await confirmClose();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException
            or InvalidCastException)
        {
            confirmed = false;
        }
        finally
        {
            closeConfirmationRunning = false;
            StateChanged?.Invoke();
        }

        if (!confirmed) return CloseRequestResult.KeepOpen;
        if (version != outcomeVersion) return CloseRequestResult.BlockedByNonSuccess;
        if (!IsBusy) return CloseRequestResult.CloseNow;
        closeScheduled = true;
        StateChanged?.Invoke();
        return CloseRequestResult.Scheduled;
    }
}
