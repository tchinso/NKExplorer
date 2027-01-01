using System.Diagnostics;
using System.Runtime.InteropServices;
using NKExplorer.Shell;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

internal static class FrameworkShellIntegrationTests
{
    internal static async Task RunAsync(string sandbox)
    {
        TestMenuItemLayout();
        string probe = Path.Combine(AppContext.BaseDirectory, "NKExplorer.FrameworkShellComProbe.exe");
        string fixture = Path.Combine(AppContext.BaseDirectory, "NKExplorer.FrameworkShellFixture.dll");
        Check(File.Exists(probe) && File.Exists(fixture), "The .NET Framework COM test fixture was not built.");
        using (Process process = Process.Start(new ProcessStartInfo(probe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!)
        {
            try
            {
                Task<string> output = process.StandardOutput.ReadToEndAsync();
                Task<string> error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                string details = await output + await error;
                Check(process.ExitCode == 0 && details.Contains("Framework COM activation and QueryContextMenu"),
                    $"The .NET Framework COM shell extension could not be activated: {details}");
            }
            finally { if (!process.HasExited) process.Kill(); }
        }

        string file = Path.Combine(sandbox, "framework-host-fallback.txt");
        await File.WriteAllTextAsync(file, "fixture");
        var fallback = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new ShellMenuWorker(new SynchronizationContext(),
            new ShellMenuRequest(false, [file], 0, 50, 50, 97),
            (entries, limited) => fallback.TrySetResult(entries.Count > 0 && !limited),
            error => fallback.TrySetException(error), _ => { },
            frameworkFactory: () => throw new FileNotFoundException("injected missing Framework host"));
        try
        {
            worker.Start();
            Check(await fallback.Task.WaitAsync(TimeSpan.FromSeconds(40)),
                "A missing Framework host did not fall back to the built-in worker.");
        }
        finally { worker.Stop(); }
    }

    private static void TestMenuItemLayout()
    {
        int pointer = IntPtr.Size;
        Check(Marshal.SizeOf<NativeShell.MenuItemInfo>() == (pointer == 8 ? 80 : 48) &&
            Marshal.OffsetOf<NativeShell.MenuItemInfo>(nameof(NativeShell.MenuItemInfo.Submenu)).ToInt32() == (pointer == 8 ? 24 : 20) &&
            Marshal.OffsetOf<NativeShell.MenuItemInfo>(nameof(NativeShell.MenuItemInfo.ItemData)).ToInt32() == (pointer == 8 ? 48 : 32) &&
            Marshal.OffsetOf<NativeShell.MenuItemInfo>(nameof(NativeShell.MenuItemInfo.Text)).ToInt32() == (pointer == 8 ? 56 : 36) &&
            Marshal.OffsetOf<NativeShell.MenuItemInfo>(nameof(NativeShell.MenuItemInfo.TextLength)).ToInt32() == (pointer == 8 ? 64 : 40) &&
            Marshal.OffsetOf<NativeShell.MenuItemInfo>(nameof(NativeShell.MenuItemInfo.ItemBitmap)).ToInt32() == (pointer == 8 ? 72 : 44),
            "MENUITEMINFO does not match the Windows ABI.");
    }
}
