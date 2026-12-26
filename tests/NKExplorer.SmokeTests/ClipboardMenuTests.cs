using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

internal static class ClipboardMenuTests
{
    internal static void Run()
    {
        var selection = new List<string> { @"C:\source\first.txt", @"C:\source\folder" };
        var calls = new List<(string[] Paths, bool Cut)>();
        System.Windows.Forms.IDataObject? clipboard = null;
        IReadOnlyList<ShellContextAppCommand> commands = MainWindow.BuildClipboardShellCommands(
            selection, (paths, cut) =>
            {
                calls.Add((paths.ToArray(), cut));
                clipboard = WindowsClipboard.CreateFileData(paths, cut);
            });

        Check(commands.Count == 2 && commands[0] is { ShellVerb: "copy", IsEnabled: true, Visible: false } &&
            commands[1] is { ShellVerb: "cut", IsEnabled: true, Visible: false },
            "The shell copy and cut verbs were not routed through the app clipboard.");

        selection.Clear();
        string[] expected = [@"C:\source\first.txt", @"C:\source\folder"];
        commands[0].Invoke();
        Check(WindowsClipboard.TryReadFileDrop(clipboard, out string[] copied, out bool copyMoves) &&
            copied.SequenceEqual(expected) && !copyMoves,
            "A context-menu copy was not available to paste as a copy.");
        commands[1].Invoke();
        Check(WindowsClipboard.TryReadFileDrop(clipboard, out string[] cut, out bool cutMoves) &&
            cut.SequenceEqual(expected) && cutMoves,
            "A context-menu cut was not available to paste as a move.");
        Check(calls.Count == 2 && calls[0].Paths.SequenceEqual(expected) && !calls[0].Cut &&
            calls[1].Paths.SequenceEqual(expected) && calls[1].Cut,
            "A context-menu copy or cut lost the original selection or the requested operation.");

        IReadOnlyList<ShellContextAppCommand> empty = MainWindow.BuildClipboardShellCommands([], (_, _) => { });
        Check(empty.All(command => !command.IsEnabled && !command.Visible),
            "Copy or cut was enabled for an empty selection.");
        Check(WindowsClipboard.CreateFileData([], false) is null &&
            !WindowsClipboard.TryReadFileDrop(null, out _, out _),
            "An empty clipboard was offered as a file paste.");
    }
}
