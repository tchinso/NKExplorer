using System.Diagnostics;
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
                () => ShellMenuSession.ForSelection(owner.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero,
                    [file], new System.Drawing.Point(50, 50), 84),
                _ => throw new InvalidOperationException("injected menu presentation failure"),
                error => reported.TrySetResult(error), 84);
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
