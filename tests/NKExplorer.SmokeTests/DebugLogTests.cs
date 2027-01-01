using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using NKExplorer.Configuration;
using NKExplorer.Core;
using NKExplorer.Diagnostics;
using NKExplorer.FileOperations;
using NKExplorer.UI;
using CheckBox = Avalonia.Controls.CheckBox;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

internal static class DebugLogTests
{
    internal static async Task RunSettingsUiAsync(string sandbox)
    {
        string logs = Path.Combine(sandbox, "debug-ui-logs");
        var store = new SettingsStore(Path.Combine(sandbox, "debug-ui-settings"));
        store.Save(new UserSettings { EnableLongPaths = false });
        DebugLog.InitializeMain(false, logs);
        var window = new MainWindow(sandbox, store) { ShowInTaskbar = false };
        try
        {
            window.Show();
            Task cancelled = window.OpenSettingsAsync();
            SettingsWindow dialog = window.OwnedWindows.OfType<SettingsWindow>().Single();
            dialog.FindControl<CheckBox>("DebugLogBox")!.IsChecked = true;
            dialog.Close(null);
            await cancelled;
            Check(!DebugLog.IsEnabled && !store.Load().EnableDebugLogging && !Directory.Exists(logs),
                "Cancelling settings enabled debug logging or created logs.");

            Task accepted = window.OpenSettingsAsync();
            dialog = window.OwnedWindows.OfType<SettingsWindow>().Single();
            dialog.FindControl<CheckBox>("DebugLogBox")!.IsChecked = true;
            dialog.Close(dialog.BuildResult());
            await accepted;
            Check(DebugLog.IsEnabled && store.Load().EnableDebugLogging && Directory.Exists(logs),
                "Confirming settings did not immediately enable and persist debug logging.");

            Task disabled = window.OpenSettingsAsync();
            dialog = window.OwnedWindows.OfType<SettingsWindow>().Single();
            Check(dialog.FindControl<CheckBox>("DebugLogBox")!.IsChecked == true,
                "Reopening settings did not show the enabled preference.");
            dialog.FindControl<CheckBox>("DebugLogBox")!.IsChecked = false;
            dialog.Close(dialog.BuildResult());
            await disabled;
            Check(!DebugLog.IsEnabled && !store.Load().EnableDebugLogging,
                "Disabling debug logging did not take effect immediately or persist.");
        }
        finally
        {
            foreach (Window dialog in window.OwnedWindows.ToArray()) dialog.Close();
            window.Close();
            DebugLog.Shutdown();
        }
    }

    internal static async Task RunPreviewCancellationUiAsync(string sandbox)
    {
        string directory = Path.Combine(sandbox, "debug-preview-logs");
        DebugLog.InitializeMain(true, directory);
        using var cache = new PreviewImageCache(1);
        var extractionCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            cache.PixelExtractorOverride = async (_, _, _, token) =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                    return null;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw new OperationCanceledException("expected preview reset cancellation", token);
                }
                finally { extractionCanceled.TrySetResult(); }
            };
            var entry = new FileEntry("preview.png", Path.Combine(sandbox, "preview.png"), false, 1,
                DateTimeOffset.UnixEpoch, FileAttributes.Normal);
            var preview = new EntryPreview(entry, cache);
            cache.RequestIcon(preview);
            cache.Reset();

            await extractionCanceled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            string log = string.Join("\n", Directory.GetFiles(directory, "*.log").Select(ReadShared));
            Check(log.Contains("[cancellation] An obsolete preview request was cancelled.") &&
                log.Contains("expected preview reset cancellation"),
                "A preview cancelled by navigation was not identified as a cancellation.");
            Check(!preview.HasIcon, "A cancelled preview was applied after navigation.");
        }
        finally { DebugLog.Shutdown(); }
    }

    internal static async Task RunAsync(string sandbox)
    {
        string directory = Path.Combine(sandbox, "debug-logs");
        DebugLog.InitializeMain(false, directory);
        Process? worker = null;
        try
        {
            DebugLog.Event("test", "parent-disabled-before");
            Check(!Directory.Exists(directory), "Disabled logging created a directory.");

            string executable = Environment.ProcessPath!;
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
            start.ArgumentList.Add("--nk-debug-worker-probe");
            DebugLog.ConfigureWorker(start);
            worker = Process.Start(start)!;
            Check(await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) == "ready",
                "The worker probe did not start.");
            await SendAsync(worker, "worker-disabled-before");
            Check(!Directory.Exists(directory), "A worker started while disabled wrote a log.");

            Check(DebugLog.SetEnabled(true, out string? error), "Logging could not be enabled: " + error);
            DebugLog.Event("test", "parent-enabled-한글");
            Trace.WriteLine("diagnostic trace listener marker");
            using (var source = new DiagnosticTestEventSource()) source.Warning("diagnostic eventsource marker");
            try { ThrowMarker(); }
            catch (InvalidOperationException) { }
            using (var expected = new CancellationTokenSource())
            using (var unrelated = new CancellationTokenSource())
            {
                expected.Cancel();
                unrelated.Cancel();
                using (DebugLog.ClassifyExpectedCancellation(expected.Token))
                {
                    try { await AwaitExpectedCancellationMarkerAsync(expected.Token); }
                    catch (OperationCanceledException) { }
                    await Task.Run(() =>
                    {
                        try { throw new OperationCanceledException("expected scoped cancellation", expected.Token); }
                        catch (OperationCanceledException) { }
                    });
                    try { throw new OperationCanceledException("unrelated cancellation marker", unrelated.Token); }
                    catch (OperationCanceledException) { }
                    DebugLog.Exception("test", "explicit cancellation marker",
                        new OperationCanceledException(expected.Token));
                }
                try { throw new OperationCanceledException("unscoped cancellation marker", expected.Token); }
                catch (OperationCanceledException) { }
            }
            using (var uncanceled = new CancellationTokenSource())
            using (DebugLog.ClassifyExpectedCancellation(uncanceled.Token))
            {
                try { throw new OperationCanceledException("uncanceled token marker", uncanceled.Token); }
                catch (OperationCanceledException) { }
            }
            Parallel.For(0, 12, index => DebugLog.Event("parallel", $"parallel-entry-{index:D2}"));
            await SendAsync(worker, "worker-enabled-first");

            var transferStart = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
                transferStart.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
            transferStart.ArgumentList.Add(TransferWorker.Argument);
            DebugLog.ConfigureWorker(transferStart);
            using (Process transfer = Process.Start(transferStart)!)
            {
                await transfer.StandardInput.WriteAsync("{invalid-json");
                transfer.StandardInput.Close();
                string response = await transfer.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(15));
                await transfer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Check(transfer.ExitCode == TransferWorker.FailedExitCode && response.Contains("failed"),
                    "Diagnostic output corrupted the transfer worker protocol.");
            }
            if (Environment.GetEnvironmentVariable("NKEXPLORER_TEST_PUBLISHED_EXE") is { Length: > 0 } published)
                await TestPublishedWorkerAsync(published, directory);

            Check(DebugLog.SetEnabled(false, out _), "Logging could not be disabled.");
            DebugLog.Event("test", "parent-disabled-after");
            await SendAsync(worker, "worker-disabled-after");
            Check(DebugLog.SetEnabled(true, out error), "Logging could not be re-enabled: " + error);
            await SendAsync(worker, "worker-enabled-again");
            Check(DebugLog.SetEnabled(false, out _), "Logging could not be disabled after re-enabling.");

            worker.StandardInput.Close();
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Check(worker.ExitCode == 0, "The worker probe failed: " + await worker.StandardError.ReadToEndAsync());

            string logs = string.Join("\n", Directory.GetFiles(directory, "*.log").Select(ReadShared));
            Check(logs.Contains("parent-enabled-한글") && logs.Contains("worker-enabled-first") &&
                logs.Contains("worker-enabled-again") && logs.Contains("worker=True"),
                "Enabled events were not recorded by both processes in UTF-8.");
            Check(!logs.Contains("parent-disabled-before") && !logs.Contains("parent-disabled-after") &&
                !logs.Contains("worker-disabled-before") && !logs.Contains("worker-disabled-after"),
                "An event was recorded while debug logging was disabled.");
            Check(logs.Contains("deliberate caught diagnostic exception") && logs.Contains(nameof(ThrowMarker)) &&
                logs.Contains("HRESULT=0x80131509") && logs.Contains("Current stack:"),
                "A caught exception was missing its message, stack or HRESULT.");
            Check(logs.Contains("[trace] diagnostic trace listener marker") &&
                logs.Contains("[eventsource] source=NKExplorer-SmokeTest") && logs.Contains("diagnostic eventsource marker"),
                "Trace or EventSource diagnostics were not captured.");
            Check(logs.Contains("[cancellation] An obsolete preview request was cancelled.") &&
                logs.Contains(nameof(AwaitExpectedCancellationMarkerAsync)) && logs.Contains("expected scoped cancellation"),
                "A scoped preview cancellation was not recorded as a cancellation during async execution.");
            Check(logs.Contains("unrelated cancellation marker") && logs.Contains("unscoped cancellation marker") &&
                logs.Contains("uncanceled token marker") && logs.Contains("explicit cancellation marker"),
                "The cancellation filter suppressed an unrelated or explicitly logged exception.");
            Check(logs.Contains("Could not read the transfer request") && logs.Contains("JsonException"),
                "A real transfer worker failure was not recorded with its exception.");
            for (int index = 0; index < 12; index++)
                Check(logs.Contains($"parallel-entry-{index:D2}"), "A concurrent log event was lost.");
        }
        finally
        {
            if (worker is { HasExited: false })
            {
                worker.Kill(entireProcessTree: true);
                await worker.WaitForExitAsync();
            }
            worker?.Dispose();
            DebugLog.Shutdown();
        }

        string blocked = Path.Combine(sandbox, "debug-log-blocked");
        File.WriteAllText(blocked, "a file cannot contain a log directory");
        DebugLog.InitializeMain(true, Path.Combine(blocked, "logs"));
        try
        {
            Check(!DebugLog.IsEnabled && DebugLog.StartupFailure is not null,
                "An unwritable startup log location did not report failure.");
            Check(!DebugLog.SetEnabled(true, out string? failure) && !string.IsNullOrWhiteSpace(failure),
                "An unwritable log location falsely reported success.");
        }
        finally { DebugLog.Shutdown(); }

        string retention = Path.Combine(sandbox, "debug-log-retention");
        Directory.CreateDirectory(retention);
        for (int index = 0; index < 23; index++)
        {
            string path = Path.Combine(retention, $"nkexplorer-old-{index:D2}.log");
            File.WriteAllText(path, "old");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(index - 30));
        }
        File.WriteAllText(Path.Combine(retention, "unrelated.txt"), "keep");
        DebugLog.InitializeMain(true, retention);
        try
        {
            Check(DebugLog.IsEnabled && Directory.GetFiles(retention, "nkexplorer-*.log").Length == 20 &&
                File.Exists(Path.Combine(retention, "unrelated.txt")),
                "Log retention did not keep the newest 20 log files and unrelated files.");
            DebugLog.Event("rotation", new string('x', 5 * 1024 * 1024));
            DebugLog.Event("rotation", "after-size-rotation");
            Check(Directory.GetFiles(retention, "nkexplorer-*.log").Length == 20 &&
                Directory.GetFiles(retention, "nkexplorer-*.log").Any(path => ReadShared(path).Contains("after-size-rotation")),
                "A full log did not rotate while respecting the retention limit.");
        }
        finally { DebugLog.Shutdown(); }
    }

    private static async Task SendAsync(Process worker, string message)
    {
        await worker.StandardInput.WriteLineAsync(message);
        await worker.StandardInput.FlushAsync();
        Check(await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) == "ack",
            "The worker probe did not acknowledge a message.");
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task TestPublishedWorkerAsync(string executable, string directory)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(TransferWorker.Argument);
        DebugLog.ConfigureWorker(start);
        using Process process = Process.Start(start)!;
        int pid = process.Id;
        await process.StandardInput.WriteAsync("{invalid-json");
        process.StandardInput.Close();
        string response = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(30));
        string error = await process.StandardError.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Check(process.ExitCode == TransferWorker.FailedExitCode && response.Contains("failed"),
            "The published transfer worker did not return its failure response: " + error);
        string[] files = Directory.GetFiles(directory, $"nkexplorer-*-{pid}-*.log");
        Check(files.Length > 0, "The published transfer worker did not create a log: " + error);
        string content = string.Join("\n", files.Select(File.ReadAllText));
        Check(content.Contains("JsonException") && content.Contains("Could not read the transfer request") &&
            content.Contains("HRESULT=0x") && content.Contains("TransferWorker.cs:line"),
            "The published worker log omitted its exception, error code or source line.");
        Match match = Regex.Match(content, @"Started pid=(\d+); ready=True");
        Check(match.Success, "The published worker did not start its independent diagnostic monitor.");
        int monitorPid = int.Parse(match.Groups[1].Value);
        try
        {
            using Process monitor = Process.GetProcessById(monitorPid);
            await monitor.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (ArgumentException) { }
        string monitorLogs = string.Join("\n", Directory.GetFiles(directory, $"nkexplorer-*-{monitorPid}-*.log").Select(ReadShared));
        Check(monitorLogs.Contains($"[process-exit] pid={pid};") && monitorLogs.Contains($"exitCode=0x{unchecked((uint)process.ExitCode):X8}"),
            "The published monitor did not report the transfer worker exit.");
    }

    private static void ThrowMarker() => throw new InvalidOperationException("deliberate caught diagnostic exception");

    private static async Task AwaitExpectedCancellationMarkerAsync(CancellationToken token) =>
        await Task.Delay(Timeout.InfiniteTimeSpan, token);

    [EventSource(Name = "NKExplorer-SmokeTest")]
    private sealed class DiagnosticTestEventSource : EventSource
    {
        [Event(1, Level = EventLevel.Warning)]
        internal void Warning(string message) => WriteEvent(1, message);
    }
}
