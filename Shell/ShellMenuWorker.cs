using System.Windows.Forms;
using NKExplorer.Diagnostics;

namespace NKExplorer.Shell;

/// <summary>
/// Shell extensions are third-party COM code and can take seconds to load.
/// Keep their STA, message loop, menu and command execution off the UI thread.
/// </summary>
internal sealed class ShellMenuWorker
{
    private readonly object stateLock = new();
    private readonly SynchronizationContext ui;
    private readonly Func<ShellMenuSession> createSession;
    private readonly Action<IReadOnlyList<ShellMenuEntry>> ready;
    private readonly Action<Exception> failed;
    private readonly long requestId;
    private SynchronizationContext? worker;
    private ShellMenuSession? session;
    private bool stopped;
    private int pendingCommands;

    internal ShellMenuWorker(SynchronizationContext ui, Func<ShellMenuSession> createSession,
        Action<IReadOnlyList<ShellMenuEntry>> ready, Action<Exception> failed, long requestId = 0)
    {
        this.ui = ui;
        this.createSession = createSession;
        this.ready = ready;
        this.failed = failed;
        this.requestId = requestId;
    }

    internal void Start()
    {
        var thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "NKExplorer shell menu"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void Run()
    {
        DebugLog.Event("context-menu", $"id={requestId}; shell worker started; apartment={Thread.CurrentThread.GetApartmentState()}.");
        WindowsFormsSynchronizationContext? context = null;
        try
        {
            Application.OleRequired();
            DebugLog.Event("context-menu", $"id={requestId}; OLE initialized.");
            context = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            lock (stateLock)
            {
                if (stopped) return;
                worker = context;
            }

            DebugLog.Event("context-menu", $"id={requestId}; creating shell session.");
            session = createSession();
            DebugLog.Event("context-menu", $"id={requestId}; reading shell entries.");
            IReadOnlyList<ShellMenuEntry> entries = session.ReadEntries();
            DebugLog.Event("context-menu", $"id={requestId}; read {entries.Count} shell entries.");
            lock (stateLock)
            {
                if (stopped) return;
            }
            ui.Post(_ =>
            {
                try { ready(entries); }
                catch (Exception error) { ReportFailure(error); }
            }, null);
            Application.Run();
        }
        catch (Exception exception)
        {
            bool report;
            lock (stateLock) report = !stopped;
            if (report) ReportFailure(exception);
            else DebugLog.Exception("context-menu", $"id={requestId}; shell worker failed after closing.", exception);
        }
        finally
        {
            DebugLog.Event("context-menu", $"id={requestId}; releasing shell session.");
            try { session?.Dispose(); }
            catch (Exception error) { DebugLog.Exception("context-menu", $"id={requestId}; shell session cleanup failed.", error); }
            session = null;
            lock (stateLock) worker = null;
            try { context?.Dispose(); }
            catch (Exception error) { DebugLog.Exception("context-menu", $"id={requestId}; shell thread cleanup failed.", error); }
            DebugLog.Event("context-menu", $"id={requestId}; shell worker stopped.");
        }
    }

    internal void Invoke(Action<ShellMenuSession> action)
    {
        lock (stateLock)
        {
            if (stopped || worker is null) return;
            pendingCommands++;
            worker.Post(_ =>
            {
                try
                {
                    if (session is not null) action(session);
                }
                catch (Exception exception)
                {
                    ReportFailure(exception);
                }
                finally
                {
                    bool exit;
                    lock (stateLock)
                    {
                        pendingCommands--;
                        exit = stopped && pendingCommands == 0;
                    }
                    // Never interrupt an extension's nested modal loop by posting
                    // ExitThread while an InvokeCommand/TrackPopupMenu is active.
                    if (exit) Application.ExitThread();
                }
            }, null);
        }
    }

    private void ReportFailure(Exception error)
    {
        DebugLog.Exception("context-menu", $"id={requestId}; shell operation failed.", error);
        try
        {
            ui.Post(_ =>
            {
                try { failed(error); }
                catch (Exception callbackError)
                {
                    DebugLog.Exception("context-menu", $"id={requestId}; failure reporting failed.", callbackError);
                }
            }, null);
        }
        catch (Exception postError)
        {
            DebugLog.Exception("context-menu", $"id={requestId}; could not report shell failure to UI.", postError);
        }
    }

    internal void Stop()
    {
        lock (stateLock)
        {
            if (stopped) return;
            stopped = true;
            if (pendingCommands == 0) worker?.Post(_ => Application.ExitThread(), null);
        }
    }
}
