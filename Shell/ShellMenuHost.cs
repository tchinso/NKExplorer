using System.ComponentModel;
using System.Drawing;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using NKExplorer.Diagnostics;

namespace NKExplorer.Shell;

/// <summary>Owns the native shell session in a disposable process and STA.</summary>
internal static class ShellMenuHost
{
    internal const string Argument = "--nk-shell-menu-worker";
    internal static bool IsInvocation(string[] args) => args.Length == 1 && args[0] == Argument;

    internal static int Run()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var outputLock = new object();
        void Send(ShellMenuMessage message)
        {
            lock (outputLock) output.WriteLine(JsonSerializer.Serialize(message));
        }

        using var cancellation = new CancellationTokenSource();
        try
        {
            ShellMenuMessage? initial = JsonSerializer.Deserialize<ShellMenuMessage>(input.ReadLine() ?? "");
            ShellMenuRequest? request = initial?.Request;
            if (initial?.Type != "initialize" || request is null || request.Paths.Length == 0 ||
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
            IReadOnlyList<ShellMenuEntry> entries = session.ReadEntries();
            Send(new ShellMenuMessage("ready", Entries: entries));

            bool Intercept(uint command, string[]? verbs)
            {
                string? verb = command == ShellMenuSession.AppPasteCommand ? "paste" : session.GetVerb(command);
                if (verb is null || verbs is null || !verbs.Contains(verb, StringComparer.OrdinalIgnoreCase)) return false;
                Send(new ShellMenuMessage("app", Verb: verb));
                return true;
            }

            void Execute(ShellMenuMessage message)
            {
                try
                {
                    if (message.Type == "invoke")
                    {
                        if (!Intercept(message.Command, message.AppVerbs)) session.Invoke(message.Command);
                    }
                    else if (message.Type == "original")
                    {
                        session.ShowOriginal(new Point(message.X, message.Y), cancellation.Token,
                            message.PasteAvailable, command => Intercept(command, message.AppVerbs));
                    }
                    else throw new InvalidDataException("알 수 없는 Windows 메뉴 명령입니다.");
                    Send(new ShellMenuMessage("done"));
                }
                catch (Exception error)
                {
                    DebugLog.Exception("context-menu-worker", "Shell command failed.", error);
                    Send(new ShellMenuMessage("error", Error: error.Message));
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
                        ShellMenuMessage? message = JsonSerializer.Deserialize<ShellMenuMessage>(line);
                        if (message?.Type == "cancel") cancellation.Cancel();
                        else if (message is not null) context.Post(_ => Execute(message), null);
                    }
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException or JsonException)
                {
                    DebugLog.Exception("context-menu-worker", "Could not receive a shell command.", error);
                }
                finally
                {
                    try { cancellation.Cancel(); }
                    catch (ObjectDisposedException) { }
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
            try { Send(new ShellMenuMessage("error", Error: error.Message)); }
            catch (IOException) { }
            return 1;
        }
    }
}
