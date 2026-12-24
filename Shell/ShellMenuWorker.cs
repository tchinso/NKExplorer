using System.Windows.Forms;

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
    private SynchronizationContext? worker;
    private ShellMenuSession? session;
    private bool stopped;
    private int pendingCommands;

    internal ShellMenuWorker(SynchronizationContext ui, Func<ShellMenuSession> createSession,
        Action<IReadOnlyList<ShellMenuEntry>> ready, Action<Exception> failed)
    {
        this.ui = ui;
        this.createSession = createSession;
        this.ready = ready;
        this.failed = failed;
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
        WindowsFormsSynchronizationContext? context = null;
        try
        {
            Application.OleRequired();
            context = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            lock (stateLock)
            {
                if (stopped) return;
                worker = context;
            }

            session = createSession();
            IReadOnlyList<ShellMenuEntry> entries = session.ReadEntries();
            lock (stateLock)
            {
                if (stopped) return;
            }
            ui.Post(_ => ready(entries), null);
            Application.Run();
        }
        catch (Exception exception)
        {
            bool report;
            lock (stateLock) report = !stopped;
            if (report) ui.Post(_ => failed(exception), null);
        }
        finally
        {
            session?.Dispose();
            session = null;
            lock (stateLock) worker = null;
            context?.Dispose();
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
                    ui.Post(_ => failed(exception), null);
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
