using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using Microsoft.Win32;
using NKExplorer.Configuration;

namespace NKExplorer.Shell;

internal enum LongPathEnableOutcome { NotRequested, AlreadyEnabled, Enabled, Cancelled, Failed }

internal sealed record LongPathEnableResult(LongPathEnableOutcome Outcome, string? Message = null)
{
    internal bool Succeeded => Outcome is LongPathEnableOutcome.NotRequested or LongPathEnableOutcome.AlreadyEnabled or LongPathEnableOutcome.Enabled;
}

/// <summary>Enables Windows' machine-wide long-path option only after it is requested in settings.</summary>
internal static class WindowsLongPaths
{
    private const string RegistryPath = @"SYSTEM\CurrentControlSet\Control\FileSystem";
    private const string ValueName = "LongPathsEnabled";
    private const string RegArguments = "add \"HKLM\\SYSTEM\\CurrentControlSet\\Control\\FileSystem\" /v LongPathsEnabled /t REG_DWORD /d 1 /f /reg:64";

    internal static Task<LongPathEnableResult> ApplyPreferenceAsync(UserSettings requested) =>
        ApplyPreferenceAsync(requested, EnsureEnabledAsync);

    /// <summary>An unchecked option is app-local: it never changes the machine setting.</summary>
    internal static async Task<LongPathEnableResult> ApplyPreferenceAsync(UserSettings requested,
        Func<Task<LongPathEnableResult>> ensureEnabled)
    {
        if (!requested.EnableLongPaths) return new(LongPathEnableOutcome.NotRequested);
        LongPathEnableResult result = await ensureEnabled();
        if (!result.Succeeded) requested.EnableLongPaths = false;
        return result;
    }

    internal static Task<LongPathEnableResult> EnsureEnabledAsync() => EnsureEnabledCoreAsync(
        ReadEnabled, AdministratorLaunch.IsCurrentProcessElevated, WriteEnabled,
        StartElevatedRegAsync, Environment.SystemDirectory);

    /// <summary>Injectable OS operations keep consent and registry checks testable without changing the computer.</summary>
    internal static async Task<LongPathEnableResult> EnsureEnabledCoreAsync(Func<bool> readEnabled,
        Func<bool> isElevated, Action writeEnabled, Func<ProcessStartInfo, Task<int>> runElevated,
        string systemDirectory)
    {
        try
        {
            if (readEnabled()) return new(LongPathEnableOutcome.AlreadyEnabled);

            if (isElevated()) writeEnabled();
            else
            {
                int exitCode = await runElevated(BuildRegStartInfo(systemDirectory));
                if (exitCode != 0)
                    return new(LongPathEnableOutcome.Failed, $"Windows 설정 명령이 실패했습니다. (종료 코드: {exitCode})");
            }

            if (!readEnabled())
                return new(LongPathEnableOutcome.Failed, "Windows 레지스트리에서 적용된 값을 확인하지 못했습니다. 그룹 정책 또는 권한을 확인해 주세요.");
            return new(LongPathEnableOutcome.Enabled);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            return new(LongPathEnableOutcome.Cancelled, "관리자 권한 요청이 취소되었습니다.");
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or UnauthorizedAccessException or
            SecurityException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return new(LongPathEnableOutcome.Failed, exception.Message);
        }
    }

    internal static ProcessStartInfo BuildRegStartInfo(string systemDirectory)
    {
        if (string.IsNullOrWhiteSpace(systemDirectory) || !Path.IsPathFullyQualified(systemDirectory))
            throw new InvalidOperationException("Windows 시스템 폴더를 찾을 수 없습니다.");
        return new ProcessStartInfo
        {
            FileName = Path.Combine(systemDirectory, "reg.exe"),
            Arguments = RegArguments,
            WorkingDirectory = systemDirectory,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };
    }

    private static bool ReadEnabled()
    {
        using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey key = root.OpenSubKey(RegistryPath, writable: false)
            ?? throw new IOException("Windows 파일 시스템 설정을 찾을 수 없습니다.");
        object? value = key.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return value is not null && IsEnabledValue(value, key.GetValueKind(ValueName));
    }

    internal static bool IsEnabledValue(object? value, RegistryValueKind kind) =>
        kind == RegistryValueKind.DWord && value is int number && number == 1;

    private static void WriteEnabled()
    {
        using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey key = root.OpenSubKey(RegistryPath, writable: true)
            ?? throw new UnauthorizedAccessException("Windows 파일 시스템 설정을 열 수 없습니다.");
        key.SetValue(ValueName, 1, RegistryValueKind.DWord);
        key.Flush();
    }

    private static async Task<int> StartElevatedRegAsync(ProcessStartInfo startInfo)
    {
        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("관리자 권한 설정 프로세스를 시작하지 못했습니다.");
        await process.WaitForExitAsync();
        return process.ExitCode;
    }
}
