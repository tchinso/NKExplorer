using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;
using NKExplorer.Configuration;
using NKExplorer.Shell;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

internal static class LongPathRegistryTests
{
    internal static async Task RunAsync(string sandbox)
    {
        Check(WindowsLongPaths.IsEnabledValue(1, RegistryValueKind.DWord) &&
            !WindowsLongPaths.IsEnabledValue(0, RegistryValueKind.DWord) &&
            !WindowsLongPaths.IsEnabledValue("1", RegistryValueKind.String) &&
            !WindowsLongPaths.IsEnabledValue(1L, RegistryValueKind.QWord) &&
            !WindowsLongPaths.IsEnabledValue(null, RegistryValueKind.DWord),
            "Long-path support accepted an incorrect registry value or type.");

        int calls = 0;
        var uncheckedSettings = new UserSettings { EnableLongPaths = false };
        LongPathEnableResult result = await WindowsLongPaths.ApplyPreferenceAsync(uncheckedSettings, () =>
        {
            calls++;
            return Task.FromResult(new LongPathEnableResult(LongPathEnableOutcome.Enabled));
        });
        Check(result.Outcome == LongPathEnableOutcome.NotRequested && calls == 0 && !uncheckedSettings.EnableLongPaths,
            "Unchecking long paths changed the system option or the app setting.");

        string systemDirectory = @"C:\Windows\System32";
        bool enabled = true;
        result = await WindowsLongPaths.EnsureEnabledCoreAsync(() => enabled, () => false,
            () => throw new Exception("Unexpected registry write"),
            _ => throw new Exception("Unexpected elevation"), systemDirectory);
        Check(result.Outcome == LongPathEnableOutcome.AlreadyEnabled, "An enabled value requested elevation.");

        enabled = false;
        bool launched = false;
        result = await WindowsLongPaths.EnsureEnabledCoreAsync(() => enabled, () => false,
            () => throw new Exception("Unelevated process tried to write"), start =>
            {
                launched = true;
                Check(start.FileName == Path.Combine(systemDirectory, "reg.exe") && start.WorkingDirectory == systemDirectory &&
                    start.UseShellExecute && start.Verb == "runas" && start.WindowStyle == ProcessWindowStyle.Hidden &&
                    start.Arguments == "add \"HKLM\\SYSTEM\\CurrentControlSet\\Control\\FileSystem\" /v LongPathsEnabled /t REG_DWORD /d 1 /f /reg:64",
                    "The elevation request did not use the fixed Windows executable and registry value.");
                enabled = true;
                return Task.FromResult(0);
            }, systemDirectory);
        Check(launched && result.Outcome == LongPathEnableOutcome.Enabled && enabled,
            "A successful elevated write was not verified.");

        enabled = false;
        result = await WindowsLongPaths.EnsureEnabledCoreAsync(() => enabled, () => true,
            () => enabled = true, _ => throw new Exception("An already elevated process requested UAC"), systemDirectory);
        Check(result.Outcome == LongPathEnableOutcome.Enabled && enabled, "An elevated process failed to set the value.");

        enabled = false;
        result = await WindowsLongPaths.EnsureEnabledCoreAsync(() => enabled, () => false, () => { },
            _ => Task.FromResult(0), systemDirectory);
        Check(result.Outcome == LongPathEnableOutcome.Failed, "A successful command without a registry change was accepted.");

        result = await WindowsLongPaths.EnsureEnabledCoreAsync(() => false, () => false, () => { },
            _ => Task.FromResult(5), systemDirectory);
        Check(result.Outcome == LongPathEnableOutcome.Failed, "A failing registry command was accepted.");

        var requested = new UserSettings { EnableLongPaths = true, RecentLimit = 27 };
        result = await WindowsLongPaths.ApplyPreferenceAsync(requested, () => WindowsLongPaths.EnsureEnabledCoreAsync(
            () => false, () => false, () => { }, _ => throw new Win32Exception(1223), systemDirectory));
        Check(result.Outcome == LongPathEnableOutcome.Cancelled && !requested.EnableLongPaths && requested.RecentLimit == 27,
            "Cancelling UAC did not leave long paths disabled while preserving the other preference.");

        result = await WindowsLongPaths.EnsureEnabledCoreAsync(() => throw new UnauthorizedAccessException("denied"),
            () => false, () => { }, _ => throw new Exception("Unexpected elevation"), systemDirectory);
        Check(result.Outcome == LongPathEnableOutcome.Failed, "A registry read failure was not reported.");
    }
}
