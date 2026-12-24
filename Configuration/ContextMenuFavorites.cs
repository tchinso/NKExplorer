namespace NKExplorer.Configuration;

/// <summary>Commands always provided by NKExplorer cannot become removable shell favorites.</summary>
internal static class ContextMenuFavorites
{
    private static readonly HashSet<string> BuiltInLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "paste", "붙여넣기", "rename", "이름 바꾸기", "이름 변경",
        "삭제 취소", "이름 바꾸기 취소", "이름바꾸기 취소", "windows 원본 메뉴", "더 보기"
    };

    internal static bool IsBuiltIn(string id)
    {
        if (id.Equals("verb:paste", StringComparison.OrdinalIgnoreCase) ||
            id.Equals("verb:rename", StringComparison.OrdinalIgnoreCase)) return true;
        if (!id.StartsWith("label:/", StringComparison.OrdinalIgnoreCase)) return false;
        string label = id[7..];
        return !label.Contains('/') && BuiltInLabels.Contains(label.Trim());
    }
}
