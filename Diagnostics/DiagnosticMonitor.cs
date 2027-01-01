using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace NKExplorer.Diagnostics;

/// <summary>Observes process termination independently of the process being diagnosed.</summary>
internal static class DiagnosticMonitor
{
    internal const string Argument = "--nk-diagnostic-monitor";
    private const string ReadyVariable = "NKEXPLORER_DIAGNOSTIC_READY";
    private static readonly object Sync = new();
    private static bool configured;
    private static Process? monitor;

    internal static bool IsInvocation(string[] args) => args.Length > 0 && args[0] == Argument;

    internal static void Enable()
    {
        configured = true;
        StartIfEnabled();
    }

    internal static void StartIfEnabled()
    {
        if (!configured || !DebugLog.IsEnabled) return;
        lock (Sync)
        {
            try
            {
                if (monitor is { HasExited: false }) return;
                monitor?.Dispose();
                monitor = null;

                string? executable = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(executable)) throw new InvalidOperationException("No executable path is available.");
                using Process current = Process.GetCurrentProcess();
                var start = new ProcessStartInfo(executable)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
                {
                    string? assembly = Assembly.GetEntryAssembly()?.Location;
                    if (string.IsNullOrWhiteSpace(assembly)) throw new InvalidOperationException("No entry assembly path is available.");
                    start.ArgumentList.Add(assembly);
                }
                start.ArgumentList.Add(Argument);
                start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                start.ArgumentList.Add(current.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
                start.ArgumentList.Add(Path.GetFileName(executable));
                string readyName = @"Local\NKExplorer-DiagnosticReady-" + Guid.NewGuid().ToString("N");
                using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyName);
                start.Environment[ReadyVariable] = readyName;
                DebugLog.ConfigureWorker(start);
                monitor = Process.Start(start) ?? throw new InvalidOperationException("The diagnostic monitor did not start.");
                monitor.StandardInput.Close();
                monitor.OutputDataReceived += (_, args) =>
                {
                    if (!string.IsNullOrEmpty(args.Data)) DebugLog.Event("diagnostic-monitor-output", args.Data);
                };
                monitor.ErrorDataReceived += (_, args) =>
                {
                    if (!string.IsNullOrEmpty(args.Data)) DebugLog.Event("diagnostic-monitor-error", args.Data);
                };
                monitor.BeginOutputReadLine();
                monitor.BeginErrorReadLine();
                bool confirmed = ready.WaitOne(TimeSpan.FromSeconds(3));
                DebugLog.Event("diagnostic-monitor", $"Started pid={monitor.Id}; ready={confirmed}.");
            }
            catch (Exception error)
            {
                DebugLog.Exception("diagnostic-monitor", "Could not start the process monitor; normal operation continues.", error);
            }
        }
    }

    internal static int Run(string[] args)
    {
        if (args.Length != 4 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) ||
            !long.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out long startTicks)) return 2;

        DebugLog.InitializeWorker("Diagnostic monitor", collectRuntimeDiagnostics: false);
        try
        {
            using Process target = Process.GetProcessById(pid);
            if (target.StartTime.ToUniversalTime().Ticks != startTicks)
            {
                DebugLog.Event("diagnostic-monitor", $"PID {pid} belongs to a different process; monitoring stopped.");
                return 2;
            }
            // Keep a kernel handle open before the target exits; reopening a PID
            // afterwards can fail or refer to an unrelated, recycled process.
            using SafeProcessHandle targetHandle = OpenProcess(0x00100000 | 0x1000, false, pid);
            if (targetHandle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            DebugLog.Event("diagnostic-monitor", $"Watching pid={pid}; startedUtc={new DateTime(startTicks, DateTimeKind.Utc):O}; executable={args[3]}.");
            var knownModules = new Dictionary<long, string>();
            bool moduleReadFailed = false;
            RecordModuleChanges(target, knownModules, ref moduleReadFailed);
            SignalReady();
            int ticks = 0;
            uint waitResult;
            while ((waitResult = WaitForSingleObject(targetHandle, 1000)) == 0x00000102)
            {
                if (!DebugLog.IsEnabled) continue;
                target.Refresh();
                if (!moduleReadFailed || ticks % 15 == 0)
                    RecordModuleChanges(target, knownModules, ref moduleReadFailed);
                if (++ticks % 15 == 1) RecordHealth(target);
            }
            if (waitResult != 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!GetExitCodeProcess(targetHandle, out uint code)) throw new Win32Exception(Marshal.GetLastWin32Error());
            DebugLog.Event("process-exit", $"pid={pid}; executable={args[3]}; exitCode=0x{code:X8} ({unchecked((int)code)}).");
            if (code != 0 && DebugLog.IsEnabled)
                CollectWindowsCrashEvents(pid, args[3], new DateTimeOffset(startTicks, TimeSpan.Zero),
                    (code & 0x80000000) != 0 ? 15 : 1);
            return 0;
        }
        catch (Exception error)
        {
            DebugLog.Exception("diagnostic-monitor", $"Monitoring failed for pid={pid}.", error);
            return 1;
        }
        finally { DebugLog.Shutdown(); }
    }

    private static void SignalReady()
    {
        string? name = Environment.GetEnvironmentVariable(ReadyVariable);
        if (string.IsNullOrEmpty(name)) return;
        try { using EventWaitHandle ready = EventWaitHandle.OpenExisting(name); ready.Set(); }
        catch (Exception error) when (error is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException)
        {
            DebugLog.Exception("diagnostic-monitor", "Could not signal readiness.", error);
        }
    }

    private static void RecordHealth(Process target)
    {
        try
        {
            DebugLog.Event("process-health", $"pid={target.Id}; responding={target.Responding}; " +
                $"workingSet={target.WorkingSet64}; privateBytes={target.PrivateMemorySize64}; " +
                $"threads={target.Threads.Count}; handles={target.HandleCount}; cpu={target.TotalProcessorTime}.");
        }
        catch (Exception error) { DebugLog.Exception("diagnostic-monitor", "Could not read process health.", error); }
    }

    private static void RecordModuleChanges(Process target, Dictionary<long, string> known, ref bool failed)
    {
        try
        {
            var current = new Dictionary<long, string>();
            foreach (ProcessModule module in target.Modules)
            {
                long address = module.BaseAddress.ToInt64();
                string description = $"base=0x{address:X}; size={module.ModuleMemorySize}; path={module.FileName}";
                current[address] = description;
                if (!known.TryGetValue(address, out string? prior) || prior != description)
                    DebugLog.Event("native-module", $"Loaded {description}");
            }
            foreach ((long address, string description) in known)
                if (!current.ContainsKey(address)) DebugLog.Event("native-module", $"Unloaded {description}");
            known.Clear();
            foreach ((long address, string description) in current) known[address] = description;
            failed = false;
        }
        catch (Exception error)
        {
            if (!failed) DebugLog.Exception("diagnostic-monitor", "Could not enumerate target process modules.", error);
            failed = true;
        }
    }

    private static void CollectWindowsCrashEvents(int pid, string executable, DateTimeOffset started, int maximumAttempts)
    {
        // Windows may publish Application Error events a few seconds after the process exits.
        for (int attempt = 0; attempt < maximumAttempts && DebugLog.IsEnabled; attempt++)
        {
            try
            {
                var query = new EventLogQuery("Application", PathType.LogName,
                    "*[System[(EventID=1000 or EventID=1001 or EventID=1023 or EventID=1026) and TimeCreated[timediff(@SystemTime) <= 600000]]]")
                { ReverseDirection = true, TolerateQueryErrors = true };
                using var reader = new EventLogReader(query);
                int inspected = 0;
                var matched = new List<string>();
                var otherEvents = new List<string>();
                for (EventRecord? record; inspected++ < 500 && (record = reader.ReadEvent()) is not null;)
                {
                    using (record)
                    {
                        string xml = record.ToXml();
                        if (IsMatchingCrashEvent(xml, pid, executable, started)) matched.Add(xml);
                        else otherEvents.Add(xml);
                    }
                }
                if (matched.Count > 0)
                {
                    var reportIds = matched.SelectMany(ReportIds).ToHashSet();
                    foreach (string xml in matched.Concat(otherEvents.Where(xml =>
                        IsRelatedCrashEvent(xml, executable, started, reportIds))))
                        DebugLog.Event("windows-crash-event", xml);
                    return;
                }
            }
            catch (Exception error)
            {
                DebugLog.Exception("diagnostic-monitor", "Windows Application crash events could not be read.", error);
                return;
            }
            if (attempt + 1 < maximumAttempts) Thread.Sleep(1000);
        }
        DebugLog.Event("diagnostic-monitor", $"No matching Windows Application crash event was available for pid={pid}.");
    }

    /// <summary>Matches events by process ID, executable and time, never by executable alone.</summary>
    internal static bool IsMatchingCrashEvent(string xml, int pid, string executable, DateTimeOffset started)
    {
        try
        {
            XDocument document = XDocument.Parse(xml);
            XElement? root = document.Root;
            if (root is null) return false;
            XElement? time = root.Descendants().FirstOrDefault(element => element.Name.LocalName == "TimeCreated");
            if (!DateTimeOffset.TryParse((string?)time?.Attribute("SystemTime"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out DateTimeOffset timestamp) || timestamp < started.AddSeconds(-1)) return false;
            var data = root.Descendants().Where(element => element.Name.LocalName == "Data").ToArray();
            if (!data.Any(element => element.Value.Contains(executable, StringComparison.OrdinalIgnoreCase))) return false;
            foreach (XElement element in data)
            {
                string? name = (string?)element.Attribute("Name");
                string value = element.Value.Trim();
                if ((string.Equals(name, "ProcessId", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "FaultingProcessId", StringComparison.OrdinalIgnoreCase)) && MatchesPid(value, pid)) return true;
                if (name is null && MatchesPid(value, pid)) return true;
                Match match = Regex.Match(value, @"\b(?:process\s*(?:id|identifier)|pid)\s*[:=]\s*(0x[0-9a-f]+|\d+)\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                if (match.Success && MatchesPid(match.Groups[1].Value, pid)) return true;
            }
            XElement? execution = root.Descendants().FirstOrDefault(element => element.Name.LocalName == "Execution");
            string? executionPid = (string?)execution?.Attribute("ProcessID");
            if (executionPid is not null && MatchesPid(executionPid, pid)) return true;
            return false;
        }
        catch (Exception error) when (error is System.Xml.XmlException or ArgumentException or RegexMatchTimeoutException) { return false; }
    }

    private static bool MatchesPid(string value, int pid) =>
        value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(value[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int hex) && hex == pid
            : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number == pid;

    private static IEnumerable<Guid> ReportIds(string xml)
    {
        try
        {
            return XDocument.Parse(xml).Descendants().Where(element => element.Name.LocalName == "Data" &&
                    ((string?)element.Attribute("Name"))?.Contains("ReportId", StringComparison.OrdinalIgnoreCase) == true)
                .Select(element => Guid.TryParse(element.Value.Trim(), out Guid id) ? (Guid?)id : null)
                .Where(id => id.HasValue).Select(id => id!.Value).ToArray();
        }
        catch (System.Xml.XmlException) { return []; }
    }

    internal static bool IsRelatedCrashEvent(string xml, string executable, DateTimeOffset started, ISet<Guid> reportIds)
    {
        if (reportIds.Count == 0 || !xml.Contains(executable, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            XDocument document = XDocument.Parse(xml);
            XElement? time = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "TimeCreated");
            return DateTimeOffset.TryParse((string?)time?.Attribute("SystemTime"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out DateTimeOffset timestamp) && timestamp >= started.AddSeconds(-1) &&
                ReportIds(xml).Any(reportIds.Contains);
        }
        catch (Exception error) when (error is System.Xml.XmlException or ArgumentException) { return false; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
}
