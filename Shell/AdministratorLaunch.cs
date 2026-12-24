using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace NKExplorer.Shell;

internal enum ElevationOutcome
{
    /// <summary>No elevation was requested, the process is already elevated, or a child must not retry.</summary>
    ContinueNormally,
    /// <summary>A new elevated process was started; this instance must exit without a window.</summary>
    ElevatedProcessStarted,
    /// <summary>The user cancelled the Windows consent prompt; the instance continues unelevated.</summary>
    Declined,
    /// <summary>The elevated launch failed; the instance continues unelevated after notification.</summary>
    Failed
}

internal sealed record ElevationResult(ElevationOutcome Outcome, string? Message = null);

internal sealed record StartupDecision(bool ShouldContinue, string[] Arguments, ElevationResult? Elevation = null);

/// <summary>
/// Implements the opt-in "always run as administrator" startup using the standard
/// Windows runas consent. The manifest stays asInvoker so Explorer launches and
/// tests never inherit an unsolicited elevation prompt.
/// </summary>
internal static class AdministratorLaunch
{
    /// <summary>Marks an already relaunched child so a failed elevation can never loop.</summary>
    internal const string ElevationMarker = "--nk-elevated-child";

    public static bool IsCurrentProcessElevated()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception exception) when (exception is SecurityException or UnauthorizedAccessException
            or InvalidOperationException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Decides before Avalonia starts whether to relaunch elevated.</summary>
    public static StartupDecision PrepareStartup(string[] args, bool alwaysRunAsAdministrator)
    {
        ArgumentNullException.ThrowIfNull(args);
        bool hasMarker = args.Contains(ElevationMarker, StringComparer.Ordinal);
        string[] cleanArgs = args.Where(argument => !string.Equals(argument, ElevationMarker, StringComparison.Ordinal)).ToArray();
        if (!alwaysRunAsAdministrator || hasMarker)
            return new StartupDecision(true, cleanArgs);

        ElevationResult result = EnsureElevated(cleanArgs);
        return result.Outcome == ElevationOutcome.ElevatedProcessStarted
            ? new StartupDecision(false, cleanArgs, result)
            : new StartupDecision(true, cleanArgs, result);
    }

    /// <summary>The real Windows implementation used by Main.</summary>
    internal static ElevationResult EnsureElevated(string[] args)
    {
        if (IsCurrentProcessElevated()) return new ElevationResult(ElevationOutcome.ContinueNormally);
        string? processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
            return new ElevationResult(ElevationOutcome.Failed, "실행 파일 경로를 확인할 수 없어 관리자 권한으로 다시 시작하지 못했습니다.");
        return EnsureElevatedCore(args, processPath, IsDotnetHost(processPath),
            Assembly.GetEntryAssembly()?.Location, StartWithShell);
    }

    /// <summary>
    /// Testable elevation decision. Already-elevated state, host mode and the
    /// process starter are supplied explicitly so no real UAC prompt is shown.
    /// </summary>
    internal static ElevationResult EnsureElevatedCore(string[] args, string processPath, bool dotnetHost,
        string? entryAssemblyPath, Func<ProcessStartInfo, Exception?> start,
        bool alreadyElevated = false)
    {
        if (alreadyElevated) return new ElevationResult(ElevationOutcome.ContinueNormally);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(processPath);

        ProcessStartInfo info;
        try { info = BuildStartInfo(args, processPath, dotnetHost, entryAssemblyPath); }
        catch (Exception exception) when (IsExpected(exception))
        {
            return new ElevationResult(ElevationOutcome.Failed,
                "관리자 권한으로 다시 시작할 정보를 만들지 못했습니다. 일반 권한으로 계속 실행합니다.\n" + exception.Message);
        }
        Exception? failure;
        try { failure = start(info); }
        catch (Exception exception) when (IsExpected(exception)) { failure = exception; }
        if (failure is null) return new ElevationResult(ElevationOutcome.ElevatedProcessStarted);
        if (failure is Win32Exception { NativeErrorCode: 1223 })
            return new ElevationResult(ElevationOutcome.Declined,
                "관리자 권한 요청이 취소되어 일반 권한으로 계속 실행합니다.");
        return new ElevationResult(ElevationOutcome.Failed,
            "관리자 권한으로 다시 시작하지 못했습니다. 일반 권한으로 계속 실행합니다.\n" + failure.Message);
    }

    internal static ProcessStartInfo BuildStartInfo(string[] args, string processPath, bool dotnetHost,
        string? entryAssemblyPath)
    {
        string[] launchArgs;
        if (dotnetHost)
        {
            if (string.IsNullOrWhiteSpace(entryAssemblyPath) || !File.Exists(entryAssemblyPath))
                throw new InvalidOperationException("개발 실행의 진입 어셈블리를 찾을 수 없어 관리자 권한으로 다시 시작할 수 없습니다.");
            launchArgs = [entryAssemblyPath, .. args, ElevationMarker];
        }
        else launchArgs = [.. args, ElevationMarker];

        return new ProcessStartInfo
        {
            FileName = processPath,
            Arguments = JoinArguments(launchArgs),
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Environment.CurrentDirectory
        };
    }

    private static Exception? StartWithShell(ProcessStartInfo info)
    {
        try
        {
            using Process? started = Process.Start(info);
            return started is null ? new InvalidOperationException("관리자 권한 프로세스가 시작되지 않았습니다.") : null;
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return exception;
        }
    }

    private static bool IsExpected(Exception exception) =>
        exception is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException
            or System.Security.SecurityException or ArgumentException or NotSupportedException;

    private static bool IsDotnetHost(string processPath) =>
        string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase);

    /// <summary>Quotes one argument using the Windows command-line parsing rules.</summary>
    internal static string QuoteArgument(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        if (argument.Length == 0) return "\"\"";
        if (argument.IndexOfAny([' ', '\t', '"']) < 0) return argument;
        var builder = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }
            if (character == '"')
            {
                builder.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
                continue;
            }
            if (backslashes > 0)
            {
                builder.Append('\\', backslashes);
                backslashes = 0;
            }
            builder.Append(character);
        }
        builder.Append('\\', backslashes * 2).Append('"');
        return builder.ToString();
    }

    internal static string JoinArguments(IEnumerable<string> arguments) =>
        string.Join(' ', arguments.Select(QuoteArgument));
}
