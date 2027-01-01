using System.Diagnostics;
using System.IO.Compression;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using NKExplorer.Diagnostics;
using NKExplorer.Shell;
using NKExplorer.UI;
using ContextMenu = Avalonia.Controls.ContextMenu;
using MenuItem = Avalonia.Controls.MenuItem;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

internal static class ShellDiagnosticsTests
{
    internal static async Task RunIsolationAsync(string sandbox)
    {
        string directory = Path.Combine(sandbox, "isolated-shell-menu");
        Directory.CreateDirectory(directory);
        string archive = Path.Combine(directory, "한글 archive.zip");
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("entry.txt").Open())) writer.Write("fixture");

        string frameworkLogs = Path.Combine(directory, "framework-logs");
        async Task CheckRealMenuAsync(ShellMenuRequest request)
        {
            var result = new TaskCompletionSource<IReadOnlyList<ShellMenuEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
            string? helperDirectory = null;
            var worker = new ShellMenuWorker(new SynchronizationContext(), request,
                (entries, _) => result.TrySetResult(entries), error => result.TrySetException(error), _ => { },
                frameworkFactory: () =>
                {
                    FrameworkShellExecutable helper = FrameworkShellExecutable.Create();
                    helperDirectory = Path.GetDirectoryName(helper.Path);
                    return helper;
                });
            try
            {
                worker.Start();
                IReadOnlyList<ShellMenuEntry> entries = await result.Task.WaitAsync(TimeSpan.FromSeconds(40));
                Check(entries.Count > 0, "The isolated shell menu did not contain any commands.");
            }
            finally { worker.Stop(); await worker.Completion.WaitAsync(TimeSpan.FromSeconds(20)); }
            Check(helperDirectory is not null && !Directory.Exists(helperDirectory), "The temporary Framework shell host was not cleaned up.");
        }

        DebugLog.InitializeMain(true, frameworkLogs);
        try
        {
            await CheckRealMenuAsync(new ShellMenuRequest(false, [archive], 0, 50, 50, 91, ExtendedVerbs: true));
            await CheckRealMenuAsync(new ShellMenuRequest(true, [directory], 0, 50, 50, 92));
            string[] hostLogs = Directory.GetFiles(frameworkLogs, "*-framework.log");
            string content = string.Join("\n", hostLogs.Select(DiagnosticMonitorTests.ReadShared));
            Check(hostLogs.Length >= 2 && content.Contains("runtime=.NET Framework") &&
                content.Contains("QueryContextMenu starting") && content.Contains("flags=0x100") &&
                content.Contains("QueryContextMenu finished"),
                "Real menus did not run in the Framework host with the requested Shift state.");
        }
        finally { DebugLog.Shutdown(); }

        ProcessStartInfo ProbeStartInfo(string argument)
        {
            ProcessStartInfo start = ShellMenuWorker.CreateStartInfo();
            start.ArgumentList[start.ArgumentList.Count - 1] = argument;
            return start;
        }

        int attempts = 0;
        var fallback = new TaskCompletionSource<(IReadOnlyList<ShellMenuEntry> Entries, bool Limited)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fallbackWorker = new ShellMenuWorker(new SynchronizationContext(),
            new ShellMenuRequest(false, [archive], 0, 50, 50, 94),
            (entries, limited) => fallback.TrySetResult((entries, limited)),
            error => fallback.TrySetException(error), _ => { }, () =>
                Interlocked.Increment(ref attempts) == 1 ? ProbeStartInfo("--nk-shell-crash-probe") : ShellMenuWorker.CreateStartInfo());
        try
        {
            fallbackWorker.Start();
            var result = await fallback.Task.WaitAsync(TimeSpan.FromSeconds(40));
            Check(attempts == 2 && result.Limited && result.Entries.Count > 0,
                "The native crash did not trigger a usable default-only shell menu.");
        }
        finally { fallbackWorker.Stop(); }

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invoked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var commandWorker = new ShellMenuWorker(new SynchronizationContext(),
            new ShellMenuRequest(false, [archive], 0, 50, 50, 95),
            (_, _) => ready.TrySetResult(), error => invoked.TrySetException(error), verb => invoked.TrySetResult(verb),
            () => ProbeStartInfo("--nk-shell-command-probe"));
        try
        {
            commandWorker.Start();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(40));
            commandWorker.Invoke(1, ["copy"]);
            commandWorker.Stop();
            Check(await invoked.Task.WaitAsync(TimeSpan.FromSeconds(40)) == "copy",
                "An app-owned command was lost when the popup closed.");
        }
        finally { commandWorker.Stop(); }

        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var crashWorker = new ShellMenuWorker(new SynchronizationContext(),
            new ShellMenuRequest(false, [archive], 0, 50, 50, 93),
            (_, _) => failure.TrySetException(new InvalidOperationException("The crashing worker unexpectedly succeeded.")),
            error => failure.TrySetResult(error), _ => { }, () => ProbeStartInfo("--nk-shell-crash-probe"));
        try
        {
            crashWorker.Start();
            Exception error = await failure.Task.WaitAsync(TimeSpan.FromSeconds(40));
            Check(error.Message.Contains("0xC0000409", StringComparison.OrdinalIgnoreCase),
                $"The isolated native crash was not reported with its exit code: {error.Message}");
            Check(File.Exists(archive), "The application did not continue after the shell worker crashed.");
        }
        finally { crashWorker.Stop(); }
    }

    internal static async Task RunUiAsync(Window owner, string sandbox)
    {
        string directory = Path.Combine(sandbox, "shell-menu-ui");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "우클릭 테스트.txt");
        await File.WriteAllTextAsync(file, "fixture");
        string logs = Path.Combine(directory, "logs");
        DebugLog.InitializeMain(true, logs);
        using var cancellation = new CancellationTokenSource();
        ContextMenu? menu = null;
        try
        {
            menu = ShellContextMenu.Show(owner, [file], owner.PointToScreen(new Avalonia.Point(20, 20)),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase), () => { }, cancellation.Token);
            Check(menu is not null && menu.IsOpen, "A right-click did not open the file context menu.");
            bool loaded = await WaitForAsync(() => menu!.Items.OfType<MenuItem>().Any(item =>
                Equals(item.Tag, "app:original")), TimeSpan.FromSeconds(20));
            Check(loaded, "The real file context menu did not load Windows shell commands.");
            Check(menu!.Items.OfType<MenuItem>().All(item => !Equals(item.Header, "Windows 메뉴를 불러오지 못했습니다. 자세히 보기")),
                "The real file context menu reported a shell error.");
            menu.Close();
            bool stopped = await WaitForAsync(() => Directory.GetFiles(logs, "*.log")
                .Any(path => DiagnosticMonitorTests.ReadShared(path).Contains("shell worker stopped.")), TimeSpan.FromSeconds(20));
            Check(stopped, "The closed context menu did not release its shell worker.");

            var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new ShellMenuWorker(SynchronizationContext.Current ?? new DispatcherSynchronizationContext(),
                new ShellMenuRequest(false, [file], owner.TryGetPlatformHandle()?.Handle.ToInt64() ?? 0, 50, 50, 84),
                (_, _) => throw new InvalidOperationException("injected menu presentation failure"),
                error => reported.TrySetResult(error), _ => { });
            try
            {
                worker.Start();
                Exception error = await reported.Task.WaitAsync(TimeSpan.FromSeconds(20));
                Check(error.Message == "injected menu presentation failure", "A menu presentation failure was not reported.");
                worker.Stop();
                bool failedWorkerStopped = await WaitForAsync(() => Directory.GetFiles(logs, "*.log").Any(path =>
                    DiagnosticMonitorTests.ReadShared(path).Contains("id=84; shell worker stopped.")), TimeSpan.FromSeconds(20));
                Check(failedWorkerStopped, "The worker did not stop after a menu presentation failure.");
            }
            finally { worker.Stop(); }
        }
        finally
        {
            menu?.Close();
            cancellation.Cancel();
            DebugLog.Shutdown();
        }
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }

    internal static async Task RunAsync(string sandbox)
    {
        string directory = Path.Combine(sandbox, "shell-diagnostic");
        Directory.CreateDirectory(directory);
        string first = Path.Combine(directory, "한국어 file.txt");
        string second = Path.Combine(directory, "日本語 file.txt");
        await File.WriteAllTextAsync(first, "one");
        await File.WriteAllTextAsync(second, "two");
        string logs = Path.Combine(directory, "logs");
        var start = DiagnosticMonitorTests.SelfStartInfo();
        start.ArgumentList.Add("--nk-shell-selection-probe");
        start.ArgumentList.Add(logs);
        start.ArgumentList.Add(first);
        start.ArgumentList.Add(second);
        using Process process = Process.Start(start)!;
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Check(process.ExitCode == 0, $"The real shell selection probe failed: exit={process.ExitCode}.");
            string content = string.Join("\n", Directory.GetFiles(logs, "*.log").Select(DiagnosticMonitorTests.ReadShared));
            Check(content.Contains("id=42; SHParseDisplayName starting") && content.Contains(first) && content.Contains(second) &&
                content.Contains("GetUIObjectOf starting; count=2") && content.Contains("GetUIObjectOf finished") &&
                content.Contains("QueryContextMenu starting") && content.Contains("QueryContextMenu finished") &&
                content.Contains("GetMenuItemInfo starting") && content.Contains("ReadMenu finished") &&
                content.Contains("[module]"), "The real shell menu did not leave its diagnostic breadcrumbs.");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    internal static int RunSelectionProbe(string logs, string[] paths)
    {
        Exception? failure = null;
        int count = 0;
        DebugLog.InitializeMain(true, logs);
        try
        {
            var thread = new Thread(() =>
            {
                try
                {
                    System.Windows.Forms.Application.OleRequired();
                    using var session = ShellMenuSession.ForSelection(IntPtr.Zero, paths, new System.Drawing.Point(50, 50), 42);
                    count = session.ReadEntries().Count;
                }
                catch (Exception error) { failure = error; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            if (!thread.Join(TimeSpan.FromSeconds(20))) return 2;
            if (failure is not null) { DebugLog.Exception("probe", "Shell selection probe failed.", failure); return 1; }
            return count > 0 ? 0 : 1;
        }
        finally { DebugLog.Shutdown(); }
    }
}
