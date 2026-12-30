namespace NKExplorer.Configuration;

/// <summary>Commands always provided by NKExplorer cannot become removable shell favorites.</summary>
internal static class ContextMenuFavorites
{
    internal const string VerifyLabel = "검증";
    internal const string ArchiveCheckLabel = "이 폴더 및 하위 폴더의 압축파일들 오류 검사";
    internal const string VerifyFileLabel = "다음과 같은 파일인지 검사";
    internal const string VerifyFolderLabel = "다음과 같은 폴더인지 검사";

    internal const string VerifyId = "app:verify";
    internal const string ArchiveCheckId = "app:check-archives";
    internal const string VerifyFileId = "app:verify-file";
    internal const string VerifyFolderId = "app:verify-folder";

    // These IDs represent app-owned root menu items, independent of whether a
    // particular item is available for the current selection.
    internal static readonly (string Id, string Label)[] BuiltInCommands =
    [
        ("app:open-left", "왼쪽 뷰에서 열기"),
        ("app:open-right", "오른쪽 뷰에서 열기"),
        ("app:rename", "이름 변경"),
        ("app:undo-delete", "삭제 취소"),
        ("app:undo-rename", "이름 바꾸기 취소"),
        ("app:undo-move", "이동 취소"),
        ("app:paste", "붙여넣기"),
        (VerifyId, VerifyLabel),
        ("app:more", "더 보기"),
        ("app:original", "Windows 원본 메뉴")
    ];

    private static readonly HashSet<string> BuiltInLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "paste", "붙여넣기", "rename", "이름 바꾸기", "이름 변경",
        "삭제 취소", "이름 바꾸기 취소", "이름바꾸기 취소", "이동 취소",
        "왼쪽 뷰에서 열기", "오른쪽 뷰에서 열기", "windows 원본 메뉴", "더 보기",
        VerifyLabel, ArchiveCheckLabel, VerifyFileLabel, VerifyFolderLabel
    };

    internal static bool IsBuiltInId(string id) =>
        BuiltInCommands.Any(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));

    internal static string? IdForLabel(string label) => BuiltInCommands
        .FirstOrDefault(item => string.Equals(item.Label, label, StringComparison.OrdinalIgnoreCase)).Id;

    internal static string? LabelForId(string id) => BuiltInCommands
        .FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)).Label;

    /// <summary>Combine saved positions with newly added built-ins and shell favorites.</summary>
    internal static List<string> CompleteOrder(IEnumerable<string>? savedOrder, IEnumerable<string>? favoriteIds)
    {
        var favorites = new HashSet<string>(favoriteIds ?? [], StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var saved = (savedOrder ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id) && (IsBuiltInId(id) || favorites.Contains(id)))
            .Where(seen.Add).ToList();
        bool hasBuiltInPositions = saved.Any(IsBuiltInId);
        var order = hasBuiltInPositions ? saved : new List<string>();

        if (!hasBuiltInPositions)
        {
            order.AddRange(BuiltInCommands.Take(BuiltInCommands.Length - 2).Select(item => item.Id));
            order.AddRange(saved);
        }

        // New built-ins and newly starred shell commands go before the two
        // menu gateways, without changing any of the user's existing positions.
        int terminalIndex = order.FindIndex(id =>
            id.Equals("app:more", StringComparison.OrdinalIgnoreCase) ||
            id.Equals("app:original", StringComparison.OrdinalIgnoreCase));
        if (terminalIndex < 0) terminalIndex = order.Count;
        foreach (string id in BuiltInCommands.Take(BuiltInCommands.Length - 2).Select(item => item.Id).Concat(favorites))
            if (!order.Contains(id, StringComparer.OrdinalIgnoreCase)) order.Insert(terminalIndex++, id);
        foreach ((string id, _) in BuiltInCommands.TakeLast(2))
            if (!order.Contains(id, StringComparer.OrdinalIgnoreCase)) order.Add(id);
        return order;
    }

    internal static bool IsBuiltIn(string id)
    {
        if (IsBuiltInId(id)) return true;
        if (id.Equals("verb:paste", StringComparison.OrdinalIgnoreCase) ||
            id.Equals("verb:rename", StringComparison.OrdinalIgnoreCase)) return true;
        if (!id.StartsWith("label:/", StringComparison.OrdinalIgnoreCase)) return false;
        string label = id[7..];
        return !label.Contains('/') && BuiltInLabels.Contains(label.Trim());
    }
}
