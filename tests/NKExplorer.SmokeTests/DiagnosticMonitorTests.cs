using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using NKExplorer.Diagnostics;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

internal static class DiagnosticMonitorTests
{
    internal static async Task RunAsync(string sandbox)
    {
        TestEventMatching();
        await TestAbruptExitAsync(Path.Combine(sandbox, "monitor-exit"));
    }

    private static async Task TestAbruptExitAsync(string directory)
    {
        var start = SelfStartInfo();
        start.ArgumentList.Add("--nk-diagnostic-parent-probe");
        start.ArgumentList.Add(directory);
        using Process parent = Process.Start(start)!;
        int pid = parent.Id;
        try
        {
            await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));
            uint exitCode = unchecked((uint)parent.ExitCode);
            Check(exitCode == 0xC0000005,
                $"The diagnostic probe exited with an unexpected status: {parent.ExitCode}.");
            string parentLog = string.Join("\n", Directory.GetFiles(directory, $"nkexplorer-*-{pid}-*.log").Select(ReadShared));
            Match match = Regex.Match(parentLog, @"Started pid=(\d+); ready=True");
            Check(match.Success, "The diagnostic monitor did not confirm it was watching before the abrupt exit.");
            int monitorPid = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            try
            {
                using Process monitor = Process.GetProcessById(monitorPid);
                await monitor.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(35));
            }
            catch (ArgumentException) { /* It already exited after writing the result. */ }

            string logs = string.Join("\n", Directory.GetFiles(directory, "*.log").Select(ReadShared));
            Check(logs.Contains($"[process-exit] pid={pid};") && logs.Contains($"exitCode=0x{exitCode:X8}"),
                "The independent monitor did not record the abrupt native-style exit code.");
            Check(logs.Contains("[native-module] Loaded") && logs.Contains("[environment]") && logs.Contains("[assembly]"),
                "Process modules or runtime environment were absent from the diagnostic logs.");
        }
        finally
        {
            if (!parent.HasExited)
            {
                parent.Kill(entireProcessTree: true);
                await parent.WaitForExitAsync();
            }
        }
    }

    private static void TestEventMatching()
    {
        const string xml = "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>" +
            "<System><TimeCreated SystemTime='2027-01-01T13:34:00Z'/></System>" +
            "<EventData><Data Name='AppName'>NKExplorer.exe</Data><Data Name='ProcessId'>0x1234</Data>" +
            "<Data Name='ExceptionCode'>0xc0000005</Data><Data Name='ModuleName'>extension.dll</Data></EventData></Event>";
        DateTimeOffset start = DateTimeOffset.Parse("2027-01-01T13:33:00Z", CultureInfo.InvariantCulture);
        Check(DiagnosticMonitor.IsMatchingCrashEvent(xml, 0x1234, "NKExplorer.exe", start),
            "A matching Windows crash event was ignored.");
        Check(!DiagnosticMonitor.IsMatchingCrashEvent(xml, 0x1235, "NKExplorer.exe", start) &&
            !DiagnosticMonitor.IsMatchingCrashEvent(xml, 0x1234, "other.exe", start) &&
            !DiagnosticMonitor.IsMatchingCrashEvent(xml, 0x1234, "NKExplorer.exe", start.AddMinutes(2)) &&
            !DiagnosticMonitor.IsMatchingCrashEvent("<invalid", 0x1234, "NKExplorer.exe", start),
            "An unrelated or malformed Windows crash event was accepted.");

        const string reportId = "c86beaf6-081b-4141-8cda-bdd4f9158242";
        const string related = "<Event><System><TimeCreated SystemTime='2027-01-01T13:34:01Z'/></System>" +
            "<EventData><Data Name='P1'>NKExplorer.exe</Data><Data Name='ReportId'>" + reportId + "</Data></EventData></Event>";
        Check(DiagnosticMonitor.IsRelatedCrashEvent(related, "NKExplorer.exe", start, new HashSet<Guid> { Guid.Parse(reportId) }) &&
            !DiagnosticMonitor.IsRelatedCrashEvent(related, "NKExplorer.exe", start, new HashSet<Guid> { Guid.NewGuid() }),
            "A Windows Error Reporting event was not correlated by report ID.");
    }

    internal static ProcessStartInfo SelfStartInfo()
    {
        string executable = Environment.ProcessPath!;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        return start;
    }

    internal static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
