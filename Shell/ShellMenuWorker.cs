using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Text;
using System.Text.Json;
using NKExplorer.Diagnostics;

namespace NKExplorer.Shell;

/// <summary>Runs untrusted shell extensions outside the main application process.</summary>
internal sealed class ShellMenuWorker
{
    private readonly object stateLock = new();
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly SynchronizationContext ui;
    private readonly ShellMenuRequest request;
    private readonly Action<IReadOnlyList<ShellMenuEntry>, bool> ready;
    private readonly Action<Exception> failed;
    private readonly Action<string> appCommand;
    private readonly Func<ProcessStartInfo> startInfoFactory;
    private readonly Func<FrameworkShellExecutable> frameworkFactory;
    private readonly bool preferFrameworkHost;
    private Process? process;
    private bool stopped;
    private bool isReady;
    private bool commandPending;
    private CancellationTokenRegistration originalCancellation;

    internal ShellMenuWorker(SynchronizationContext ui, ShellMenuRequest request,
        Action<IReadOnlyList<ShellMenuEntry>, bool> ready, Action<Exception> failed, Action<string> appCommand,
        Func<ProcessStartInfo>? startInfoFactory = null, Func<FrameworkShellExecutable>? frameworkFactory = null)
    {
        this.ui = ui;
        this.request = request;
        this.ready = ready;
        this.failed = failed;
        this.appCommand = appCommand;
        preferFrameworkHost = startInfoFactory is null;
        this.startInfoFactory = startInfoFactory ?? CreateStartInfo;
        this.frameworkFactory = frameworkFactory ?? FrameworkShellExecutable.Create;
    }

    internal static ProcessStartInfo CreateStartInfo()
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("실행 파일 경로를 확인할 수 없습니다.");
        var start = CreateProcessStartInfo(executable);
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string? assembly = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrWhiteSpace(assembly)) throw new InvalidOperationException("실행할 어셈블리를 확인할 수 없습니다.");
            start.ArgumentList.Add(assembly);
        }
        start.ArgumentList.Add(ShellMenuHost.Argument);
        DebugLog.ConfigureWorker(start);
        return start;
    }

    private static ProcessStartInfo CreateProcessStartInfo(string executable)
    {
        return new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
    }

    private static ProcessStartInfo CreateFrameworkStartInfo(string executable)
    {
        ProcessStartInfo start = CreateProcessStartInfo(executable);
        start.ArgumentList.Add(ShellMenuHost.Argument);
        DebugLog.ConfigureWorker(start);
        return start;
    }

    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal void Start() => Completion = Task.Run(RunAsync);

    private async Task RunAsync()
    {
        try
        {
            if (preferFrameworkHost)
            {
                try
                {
                    await using var helper = frameworkFactory();
                    await RunChildAsync(request, () => CreateFrameworkStartInfo(helper.Path));
                    return;
                }
                catch (Exception error) when (CanRetry() && error is (ShellMenuProcessException or IOException or
                    UnauthorizedAccessException or System.Security.SecurityException or Win32Exception or TimeoutException or NotSupportedException))
                {
                    DebugLog.Exception("context-menu", $"id={request.RequestId}; Framework shell host failed; trying the built-in host.", error);
                }
            }
            try { await RunChildAsync(request, startInfoFactory); }
            catch (ShellMenuProcessException error) when (!request.DefaultOnly && CanRetry())
            {
                // CMF_DEFAULTONLY asks extensions that do not change the default
                // action to stay out. A second process still contains any failure.
                DebugLog.Exception("context-menu", $"id={request.RequestId}; retrying with default shell commands.", error);
                await RunChildAsync(request with { DefaultOnly = true }, startInfoFactory);
            }
        }
        catch (Exception error)
        {
            bool report;
            lock (stateLock) report = !stopped || commandPending;
            if (report)
            {
                if (error is TimeoutException)
                    error = new TimeoutException("Windows 셸 메뉴 응답 시간이 초과되었습니다.", error);
                ReportFailure(error);
            }
        }
        finally
        {
            originalCancellation.Dispose();
            DebugLog.Event("context-menu", $"id={request.RequestId}; shell worker stopped.");
        }
    }

    private bool CanRetry()
    {
        lock (stateLock) return !stopped && !isReady;
    }

    private async Task RunChildAsync(ShellMenuRequest childRequest, Func<ProcessStartInfo> factory)
    {
        Process? child = null;
        try
        {
            child = Process.Start(factory()) ?? throw new InvalidOperationException("Windows 메뉴 프로세스를 시작할 수 없습니다.");
            child.ErrorDataReceived += (_, args) =>
            {
                if (!string.IsNullOrWhiteSpace(args.Data)) DebugLog.Event("context-menu-worker-error", args.Data);
            };
            child.BeginErrorReadLine();
            lock (stateLock)
            {
                process = child;
                if (stopped) return;
            }
            DebugLog.Event("context-menu", $"id={request.RequestId}; shell worker started; pid={child.Id}; executable={child.StartInfo.FileName}.");
            await SendAsync(new ShellMenuMessage("initialize", Request: childRequest));
            string? line = await child.StandardOutput.ReadLineAsync(lifetime.Token).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(30), lifetime.Token);
            ShellMenuMessage first = await ParseResponseAsync(child, line);
            if (first.Type == "error") throw new InvalidOperationException(first.Error ?? "Windows 메뉴를 불러올 수 없습니다.");
            if (first.Type != "ready" || first.Entries is null) throw new InvalidDataException("Windows 메뉴 응답이 올바르지 않습니다.");
            lock (stateLock)
            {
                if (stopped) return;
                isReady = true;
            }
            ui.Post(_ =>
            {
                lock (stateLock) { if (stopped) return; }
                try { ready(first.Entries, childRequest.DefaultOnly); }
                catch (Exception error) { ReportFailure(error); Stop(); }
            }, null);

            while (true)
            {
                line = await child.StandardOutput.ReadLineAsync(lifetime.Token);
                ShellMenuMessage message = await ParseResponseAsync(child, line);
                if (message.Type == "app" && message.Verb is { } verb)
                {
                    ui.Post(_ =>
                    {
                        try { appCommand(verb); }
                        catch (Exception error) { ReportFailure(error); }
                    }, null);
                    continue;
                }
                if (message.Type == "error") throw new InvalidOperationException(message.Error ?? "Windows 메뉴 명령에 실패했습니다.");
                if (message.Type != "done") throw new InvalidDataException("Windows 메뉴 명령 응답이 올바르지 않습니다.");
                lock (stateLock) commandPending = false;
                break;
            }
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            lock (stateLock) { if (ReferenceEquals(process, child)) process = null; }
            if (child is not null)
            {
                Kill(child);
                try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception error) when (error is InvalidOperationException or TimeoutException or Win32Exception) { }
                child.Dispose();
            }
        }
    }

    private static async Task<ShellMenuMessage> ParseResponseAsync(Process child, string? line)
    {
        if (line is null)
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            throw new ShellMenuProcessException(unchecked((uint)child.ExitCode));
        }
        return JsonSerializer.Deserialize<ShellMenuMessage>(line) ?? throw new InvalidDataException("Windows 메뉴 응답이 비어 있습니다.");
    }

    internal void Invoke(uint command, string[] appVerbs) => Submit(new ShellMenuMessage("invoke", Command: command, AppVerbs: appVerbs));

    internal void ShowOriginal(Point point, bool? pasteAvailable, string[] appVerbs, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return;
        if (!Submit(new ShellMenuMessage("original", X: point.X, Y: point.Y,
            PasteAvailable: pasteAvailable, AppVerbs: appVerbs))) return;
        originalCancellation = cancellationToken.Register(() => _ = SendCommandAsync(new ShellMenuMessage("cancel")));
    }

    private bool Submit(ShellMenuMessage message)
    {
        lock (stateLock)
        {
            if (stopped || !isReady || commandPending) return false;
            commandPending = true;
        }
        _ = SendCommandAsync(message);
        return true;
    }

    private async Task SendCommandAsync(ShellMenuMessage message)
    {
        try { await SendAsync(message); }
        catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
            DebugLog.Exception("context-menu", $"id={request.RequestId}; could not send shell command.", error);
            Process? child;
            lock (stateLock) child = process;
            if (child is not null) Kill(child);
        }
    }

    private async Task SendAsync(ShellMenuMessage message)
    {
        await writeLock.WaitAsync(lifetime.Token);
        try
        {
            Process child;
            lock (stateLock) child = process ?? throw new InvalidOperationException("Windows 메뉴 프로세스가 종료되었습니다.");
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), lifetime.Token);
            await child.StandardInput.FlushAsync(lifetime.Token);
        }
        finally { writeLock.Release(); }
    }

    private void ReportFailure(Exception error)
    {
        DebugLog.Exception("context-menu", $"id={request.RequestId}; shell operation failed.", error);
        try
        {
            ui.Post(_ =>
            {
                try { failed(error); }
                catch (Exception callbackError) { DebugLog.Exception("context-menu", "Could not report shell failure.", callbackError); }
            }, null);
        }
        catch (Exception postError) { DebugLog.Exception("context-menu", "Could not post shell failure.", postError); }
    }

    internal void Stop()
    {
        Process? child;
        bool cancel;
        lock (stateLock)
        {
            if (stopped) return;
            stopped = true;
            cancel = !commandPending;
            child = process;
        }
        // A clicked command may show a dialog and must be allowed to finish.
        if (!cancel) return;
        lifetime.Cancel();
        if (child is not null) Kill(child);
    }

    private static void Kill(Process child)
    {
        try { if (!child.HasExited) child.Kill(); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException) { }
    }

    private sealed class ShellMenuProcessException(uint code)
        : InvalidOperationException($"Windows 셸 메뉴 프로세스가 종료되었습니다. (0x{code:X8})");
}
