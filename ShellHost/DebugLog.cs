using System.Diagnostics;
using System.Text;

namespace NKExplorer.Diagnostics;

/// <summary>Uses the main application's opt-in logging gate in the Framework host.</summary>
internal static class DebugLog
{
    private static readonly object Sync = new();
    private static readonly int Pid = Process.GetCurrentProcess().Id;
    private static EventWaitHandle? gate;
    private static string? directory;
    private static StreamWriter? writer;

    internal static void Initialize()
    {
        string? name = Environment.GetEnvironmentVariable("NKEXPLORER_DEBUG_GATE");
        directory = Environment.GetEnvironmentVariable("NKEXPLORER_DEBUG_DIRECTORY");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(directory)) return;
        try { gate = EventWaitHandle.OpenExisting(name); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException or ArgumentException) { }
    }

    internal static bool IsEnabled
    {
        get { try { return gate?.WaitOne(0) == true; } catch (ObjectDisposedException) { return false; } }
    }

    internal static void Event(string category, string message) => Write(category, message, null);
    internal static void Exception(string category, string message, Exception error) => Write(category, message, error);

    private static void Write(string category, string message, Exception? error)
    {
        if (!IsEnabled || directory is null) return;
        try
        {
            lock (Sync)
            {
                if (writer is null)
                {
                    Directory.CreateDirectory(directory);
                    string path = Path.Combine(directory, $"nkexplorer-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Pid}-framework.log");
                    writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
                    writer.WriteLine($"{DateTimeOffset.Now:O} [session] Shell menu host; pid={Pid}; runtime=.NET Framework {Environment.Version}");
                    foreach (FileInfo old in new DirectoryInfo(directory).EnumerateFiles("nkexplorer-*.log").OrderByDescending(file => file.LastWriteTimeUtc).Skip(20))
                        try { old.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
                writer.WriteLine($"{DateTimeOffset.Now:O} [pid={Pid} tid={Thread.CurrentThread.ManagedThreadId}] [{category}] {message}");
                if (error is not null) writer.WriteLine($"HRESULT=0x{error.HResult:X8}\n{error}");
            }
        }
        catch (Exception) { /* Diagnostics must not affect shell operations. */ }
    }

    internal static void Shutdown()
    {
        Event("session", "Process exiting.");
        lock (Sync)
        {
            writer?.Dispose();
            writer = null;
            gate?.Dispose();
            gate = null;
        }
    }
}

internal static class DiagnosticObservers
{
    internal static void RecordModules(string reason)
    {
        if (!DebugLog.IsEnabled) return;
        DebugLog.Event("modules", $"Snapshot started: {reason}");
        try
        {
            using Process current = Process.GetCurrentProcess();
            foreach (ProcessModule module in current.Modules)
                DebugLog.Event("module", $"base=0x{module.BaseAddress.ToInt64():X}; size={module.ModuleMemorySize}; path={module.FileName}");
        }
        catch (Exception error) { DebugLog.Exception("modules", "Module snapshot failed.", error); }
        DebugLog.Event("modules", $"Snapshot completed: {reason}");
    }
}
