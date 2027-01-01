using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Text;

namespace NKExplorer.Diagnostics;

/// <summary>Collects general runtime diagnostics while the user has enabled debug logging.</summary>
internal static class DiagnosticObservers
{
    private static readonly object Sync = new();
    private static DiagnosticEventListener? listener;
    private static bool registered;
    [ThreadStatic] private static bool insideObserver;
    [ThreadStatic] private static bool suppressTraceCapture;

    internal static void WritePlatformTrace(string message)
    {
        bool previous = suppressTraceCapture;
        suppressTraceCapture = true;
        try { Trace.WriteLine(message); }
        finally { suppressTraceCapture = previous; }
    }

    internal static void Start()
    {
        try
        {
            lock (Sync)
            {
                if (!registered)
                {
                    AppDomain.CurrentDomain.AssemblyLoad += (_, args) =>
                        DebugLog.Event("assembly", $"Loaded {args.LoadedAssembly.FullName}");
                    Trace.Listeners.Add(new DiagnosticTraceListener());
                    listener = new DiagnosticEventListener();
                    registered = true;
                }
            }

            using Process process = Process.GetCurrentProcess();
            DebugLog.Event("environment", $"executable={Environment.ProcessPath}; workingDirectory={Environment.CurrentDirectory}; " +
                $"processors={Environment.ProcessorCount}; is64BitOS={Environment.Is64BitOperatingSystem}; " +
                $"culture={CultureInfo.CurrentCulture.Name}; uiCulture={CultureInfo.CurrentUICulture.Name}; " +
                $"startedUtc={process.StartTime.ToUniversalTime():O}");
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                DebugLog.Event("assembly", $"Present {assembly.FullName}");
            RecordModules("logging enabled");
        }
        catch (Exception error)
        {
            DebugLog.Exception("diagnostics", "Could not initialize all diagnostic observers.", error);
        }
    }

    /// <summary>Records native as well as managed modules, including third-party shell extensions.</summary>
    internal static void RecordModules(string reason)
    {
        if (!DebugLog.IsEnabled) return;
        try
        {
            using Process process = Process.GetCurrentProcess();
            DebugLog.Event("modules", $"Snapshot started: {reason}");
            foreach (ProcessModule module in process.Modules)
                DebugLog.Event("module", $"base=0x{module.BaseAddress.ToInt64():X}; size={module.ModuleMemorySize}; path={module.FileName}");
            DebugLog.Event("modules", $"Snapshot completed: {reason}");
        }
        catch (Exception error)
        {
            DebugLog.Exception("diagnostics", $"Could not enumerate process modules: {reason}.", error);
        }
    }

    private sealed class DiagnosticTraceListener : TraceListener
    {
        public override void Write(string? message) => Record(message);
        public override void WriteLine(string? message) => Record(message);

        private static void Record(string? message)
        {
            if (!suppressTraceCapture && !string.IsNullOrEmpty(message)) DebugLog.Event("trace", message);
        }
    }

    private sealed class DiagnosticEventListener : EventListener
    {
        protected override void OnEventSourceCreated(EventSource source)
        {
            try { EnableEvents(source, EventLevel.Warning, EventKeywords.All); }
            catch (Exception) { /* An unavailable EventSource must not affect the application. */ }
        }

        protected override void OnEventWritten(EventWrittenEventArgs args)
        {
            if (insideObserver || !DebugLog.IsEnabled) return;
            // FirstChanceException already records these with stack traces and
            // knows which preview cancellations are expected.
            if (args.EventSource.Name == "Microsoft-Windows-DotNETRuntime" &&
                args.EventName?.StartsWith("ExceptionThrown", StringComparison.Ordinal) == true) return;
            insideObserver = true;
            try
            {
                var payload = new StringBuilder();
                if (args.Payload is not null)
                {
                    for (int index = 0; index < args.Payload.Count && index < 20; index++)
                    {
                        if (index != 0) payload.Append("; ");
                        string name = args.PayloadNames is { Count: > 0 } && index < args.PayloadNames.Count
                            ? args.PayloadNames[index] : index.ToString(CultureInfo.InvariantCulture);
                        string value = Convert.ToString(args.Payload[index], CultureInfo.InvariantCulture) ?? "(null)";
                        if (value.Length > 1024) value = value[..1024] + "…";
                        payload.Append(name).Append('=').Append(value);
                    }
                }
                DebugLog.Event("eventsource", $"source={args.EventSource.Name}; id={args.EventId}; " +
                    $"name={args.EventName}; level={args.Level}; {payload}");
            }
            catch (Exception) { /* Runtime diagnostics must never interrupt the observed event. */ }
            finally { insideObserver = false; }
        }
    }
}
