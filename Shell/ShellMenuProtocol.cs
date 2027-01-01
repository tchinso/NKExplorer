namespace NKExplorer.Shell;

// The request travels over inherited standard handles, never on the command line.
internal sealed record ShellMenuRequest(bool Background, string[] Paths, long Owner, int X, int Y, long RequestId,
    bool DefaultOnly = false, bool ExtendedVerbs = false);

internal sealed record ShellMenuMessage(
    string Type,
    ShellMenuRequest? Request = null,
    IReadOnlyList<ShellMenuEntry>? Entries = null,
    uint Command = 0,
    int X = 0,
    int Y = 0,
    bool? PasteAvailable = null,
    string[]? AppVerbs = null,
    string? Verb = null,
    string? Error = null);
