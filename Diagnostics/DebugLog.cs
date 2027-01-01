using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace NKExplorer.Diagnostics;

/// <summary>Opt-in, process-local diagnostic files shared by the UI and transfer workers.</summary>
internal static class DebugLog
{
    private const string GateVariable = "NKEXPLORER_DEBUG_GATE";
    private const string DirectoryVariable = "NKEXPLORER_DEBUG_DIRECTORY";
    private const long MaximumFileBytes = 5 * 1024 * 1024;
    private const int MaximumFiles = 20;
    private static readonly object Sync = new();
    private static readonly AsyncLocal<CancellationToken?> ExpectedCancellation = new();
    private static string directory = DefaultDirectory;
    private static string? gateName;
    private static EventWaitHandle? gate;
    private static StreamWriter? writer;
    private static bool isWorker;
    private static bool enabled;
    private static bool collectWorkerDiagnostics;
    private static int workerDiagnosticsStarted;
    private static int handlersRegistered;
    private static int sequence;
    [ThreadStatic] private static bool insideLogger;
    [ThreadStatic] private static bool checkingGate;

    internal static string DefaultDirectory
    {
        get
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root)) root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(root)) root = AppContext.BaseDirectory;
            return Path.Combine(root, "NKExplorer", "Logs");
        }
    }

    internal static string DirectoryPath => directory;
    internal static string? StartupFailure { get; private set; }

    internal static bool IsEnabled
    {
        get
        {
            if (!isWorker) return Volatile.Read(ref enabled);
            if (checkingGate) return false;
            checkingGate = true;
            try { return gate?.WaitOne(0) == true; }
            catch (ObjectDisposedException) { return false; }
            finally { checkingGate = false; }
        }
    }

    /// <summary>Creates a switch inherited by workers, including workers started before logging is enabled.</summary>
    internal static void InitializeMain(bool initiallyEnabled, string? directoryPath = null)
    {
        StartupFailure = null;
        directory = directoryPath ?? DefaultDirectory;
        isWorker = false;
        collectWorkerDiagnostics = false;
        workerDiagnosticsStarted = 0;
        gateName = @"Local\NKExplorer-Debug-" + Guid.NewGuid().ToString("N");
        try
        {
            gate = new EventWaitHandle(false, EventResetMode.ManualReset, gateName);
            RegisterHandlers();
            if (initiallyEnabled && !SetEnabled(true, out string? error)) StartupFailure = error;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or NotSupportedException)
        {
            if (initiallyEnabled) StartupFailure = error.Message;
        }
    }

    /// <summary>Transfers the live logging switch without putting paths or settings on the command line.</summary>
    internal static void ConfigureWorker(ProcessStartInfo startInfo)
    {
        if (gateName is null || gate is null) return;
        startInfo.Environment[GateVariable] = gateName;
        startInfo.Environment[DirectoryVariable] = directory;
    }

    internal static void InitializeWorker(string description = "Transfer worker", bool collectRuntimeDiagnostics = true)
    {
        string? name = Environment.GetEnvironmentVariable(GateVariable);
        string? path = Environment.GetEnvironmentVariable(DirectoryVariable);
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path)) return;
        try
        {
            gate = EventWaitHandle.OpenExisting(name);
            gateName = name;
            directory = path;
            isWorker = true;
            collectWorkerDiagnostics = collectRuntimeDiagnostics;
            workerDiagnosticsStarted = 0;
            RegisterHandlers();
            Event("worker", $"{description} started.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or WaitHandleCannotBeOpenedException or ArgumentException)
        {
            // Diagnostics must never prevent a file operation from starting.
        }
    }

    internal static bool SetEnabled(bool value, out string? error)
    {
        error = null;
        if (isWorker) return false;
        lock (Sync)
        {
            if (value == enabled) return true;
            if (value && gate is null)
            {
                error = "프로세스 간 로그 설정을 초기화하지 못했습니다. NKExplorer를 다시 시작해 주세요.";
                return false;
            }
            if (!value)
            {
                Event("session", "Debug logging disabled.");
                Volatile.Write(ref enabled, false);
                gate?.Reset();
                CloseWriter();
                return true;
            }

            try
            {
                insideLogger = true;
                OpenWriter();
                gate?.Set();
                Volatile.Write(ref enabled, true);
                WriteHeader();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                System.Security.SecurityException or ArgumentException or NotSupportedException)
            {
                Volatile.Write(ref enabled, false);
                gate?.Reset();
                CloseWriter();
                error = exception.Message;
                return false;
            }
            finally { insideLogger = false; }
        }
        DiagnosticObservers.Start();
        return true;
    }

    internal static void Event(string category, string message) => Write(category, message, null, false);

    internal static void Exception(string category, string message, Exception exception) =>
        Write(category, message, exception, false);

    private static void RegisterHandlers()
    {
        if (Interlocked.Exchange(ref handlersRegistered, 1) != 0) return;
        AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Write("unhandled", $"Terminating={args.IsTerminating}", args.ExceptionObject as Exception, true);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            Event("process-exit", $"CLR ProcessExit event; exitCode={Environment.ExitCode}.");
        TaskScheduler.UnobservedTaskException += (_, args) =>
            Write("unobserved-task", "A background task fault was not observed.", args.Exception, true);
    }

    /// <summary>Identifies a known cancellation so it is logged as cancellation rather than an error.</summary>
    internal static CancellationScope ClassifyExpectedCancellation(CancellationToken token) => new(token);

    internal readonly struct CancellationScope : IDisposable
    {
        private readonly CancellationToken? previous;

        internal CancellationScope(CancellationToken token)
        {
            previous = ExpectedCancellation.Value;
            ExpectedCancellation.Value = token;
        }

        public void Dispose() => ExpectedCancellation.Value = previous;
    }

    private static void OnFirstChance(object? sender, FirstChanceExceptionEventArgs args)
    {
        if (args.Exception is OperationCanceledException canceled &&
            ExpectedCancellation.Value is { } expected && expected.IsCancellationRequested &&
            canceled.CancellationToken == expected)
        {
            Write("cancellation", "An obsolete preview request was cancelled.", args.Exception, false);
            return;
        }

        Write("exception", "Exception thrown (may be handled by the application).", args.Exception, true);
    }

    private static void Write(string category, string message, Exception? exception, bool includeCurrentStack)
    {
        if (insideLogger || !IsEnabled) return;
        if (isWorker && collectWorkerDiagnostics && Interlocked.CompareExchange(ref workerDiagnosticsStarted, 1, 0) == 0)
        {
            DiagnosticObservers.Start();
            DiagnosticMonitor.StartIfEnabled();
        }
        insideLogger = true;
        try
        {
            lock (Sync)
            {
                if (!IsEnabled) return;
                if (writer is null) { OpenWriter(); WriteHeader(); }
                if (writer!.BaseStream.Position >= MaximumFileBytes)
                {
                    CloseWriter();
                    OpenWriter();
                    WriteHeader();
                }
                writer.WriteLine($"{DateTimeOffset.Now:O} [pid={Environment.ProcessId} tid={Environment.CurrentManagedThreadId}] [{category}] {message}");
                if (exception is not null)
                {
                    writer.WriteLine($"HRESULT=0x{exception.HResult:X8}");
                    writer.WriteLine(exception.ToString());
                }
                if (includeCurrentStack) writer.WriteLine("Current stack:\n" + Environment.StackTrace);
                writer.Flush();
            }
        }
        catch (Exception)
        {
            // Logging is best-effort and must not alter the operation being diagnosed.
        }
        finally { insideLogger = false; }
    }

    private static void OpenWriter()
    {
        Directory.CreateDirectory(directory);
        string name = $"nkexplorer-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}-{++sequence}.log";
        var stream = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        PruneOldFiles();
    }

    private static void WriteHeader()
    {
        writer!.WriteLine($"{DateTimeOffset.Now:O} [session] NKExplorer {typeof(Program).Assembly.GetName().Version}; " +
            $"pid={Environment.ProcessId}; worker={isWorker}; OS={RuntimeInformation.OSDescription}; " +
            $"architecture={RuntimeInformation.ProcessArchitecture}; runtime={RuntimeInformation.FrameworkDescription}");
        writer.Flush();
    }

    private static void PruneOldFiles()
    {
        try
        {
            foreach (FileInfo file in new DirectoryInfo(directory).EnumerateFiles("nkexplorer-*.log")
                .OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaximumFiles))
            {
                try { file.Delete(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    private static void CloseWriter()
    {
        try { writer?.Dispose(); }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
        writer = null;
    }

    internal static void Shutdown()
    {
        Event("session", "Process exiting.");
        lock (Sync)
        {
            Volatile.Write(ref enabled, false);
            CloseWriter();
            gate?.Dispose();
            gate = null;
            gateName = null;
        }
    }
}
