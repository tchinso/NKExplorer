using System.ComponentModel;
using System.Drawing;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using NKExplorer.Diagnostics;
using NKExplorer.Shell;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 1 || args[0] != "--nk-shell-menu-worker") return 2;
        DebugLog.Initialize();
        try { return Run(); }
        finally { DebugLog.Shutdown(); }
    }

    private static int Run()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        using var cancellation = new CancellationTokenSource();
        var inputSerializer = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024, RecursionLimit = 100 };
        var outputSerializer = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024, RecursionLimit = 100 };
        var outputLock = new object();
        void Send(HostMessage message)
        {
            lock (outputLock) output.WriteLine(outputSerializer.Serialize(message));
        }

        try
        {
            HostMessage? initial = inputSerializer.Deserialize<HostMessage>(input.ReadLine() ?? "");
            HostRequest? request = initial?.Request;
            if (initial?.Type != "initialize" || request?.Paths is not { Length: > 0 } ||
                (request.Background && request.Paths.Length != 1))
                throw new InvalidDataException("Windows 메뉴 요청이 올바르지 않습니다.");

            Application.OleRequired();
            using var context = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var owner = new IntPtr(request.Owner);
            var point = new Point(request.X, request.Y);
            using ShellMenuSession session = request.Background
                ? ShellMenuSession.ForBackground(owner, request.Paths[0], point, request.RequestId, request.DefaultOnly, request.ExtendedVerbs)
                : ShellMenuSession.ForSelection(owner, request.Paths, point, request.RequestId, request.DefaultOnly, request.ExtendedVerbs);
            Send(new HostMessage { Type = "ready", Entries = session.ReadEntries() });

            bool Intercept(uint command, string[]? verbs)
            {
                string? verb = command == ShellMenuSession.AppPasteCommand ? "paste" : session.GetVerb(command);
                if (verb is null || verbs is null || !verbs.Contains(verb, StringComparer.OrdinalIgnoreCase)) return false;
                Send(new HostMessage { Type = "app", Verb = verb });
                return true;
            }

            void Execute(HostMessage message)
            {
                try
                {
                    if (message.Type == "invoke")
                    {
                        if (!Intercept(message.Command, message.AppVerbs)) session.Invoke(message.Command);
                    }
                    else if (message.Type == "original")
                        session.ShowOriginal(new Point(message.X, message.Y), cancellation.Token,
                            message.PasteAvailable, command => Intercept(command, message.AppVerbs));
                    else throw new InvalidDataException("알 수 없는 Windows 메뉴 명령입니다.");
                    Send(new HostMessage { Type = "done" });
                }
                catch (Exception error)
                {
                    DebugLog.Exception("context-menu-worker", "Shell command failed.", error);
                    Send(new HostMessage { Type = "error", Error = error.Message });
                }
                finally { Application.ExitThread(); }
            }

            var reader = new Thread(() =>
            {
                try
                {
                    string? line;
                    while ((line = input.ReadLine()) is not null)
                    {
                        HostMessage? message = inputSerializer.Deserialize<HostMessage>(line);
                        if (message?.Type == "cancel") cancellation.Cancel();
                        else if (message is not null) context.Post(_ => Execute(message), null);
                    }
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException or ArgumentException or InvalidOperationException)
                {
                    DebugLog.Exception("context-menu-worker", "Could not receive a shell command.", error);
                }
                finally
                {
                    try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
                    try { context.Post(_ => Application.ExitThread(), null); }
                    catch (InvalidAsynchronousStateException) { }
                    catch (ObjectDisposedException) { }
                }
            }) { IsBackground = true, Name = "NKExplorer shell menu input" };
            reader.Start();
            Application.Run();
            return 0;
        }
        catch (Exception error)
        {
            DebugLog.Exception("context-menu-worker", "Could not create the shell menu.", error);
            try { Send(new HostMessage { Type = "error", Error = error.Message }); }
            catch (IOException) { }
            return 1;
        }
    }

    private sealed class HostRequest
    {
        public HostRequest() { }
        public bool Background { get; set; }
        public string[]? Paths { get; set; }
        public long Owner { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public long RequestId { get; set; }
        public bool DefaultOnly { get; set; }
        public bool ExtendedVerbs { get; set; }
    }

    private sealed class HostMessage
    {
        public HostMessage() { }
        public string? Type { get; set; }
        public HostRequest? Request { get; set; }
        public IReadOnlyList<ShellMenuEntry>? Entries { get; set; }
        public uint Command { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public bool? PasteAvailable { get; set; }
        public string[]? AppVerbs { get; set; }
        public string? Verb { get; set; }
        public string? Error { get; set; }
    }
}
