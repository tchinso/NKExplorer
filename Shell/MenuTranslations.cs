using System.Text;

namespace NKExplorer.Shell;

/// <summary>
/// Standard shell commands have invariant verbs. Extension-provided names remain
/// untouched so that application names and non-Latin text are never corrupted.
/// </summary>
internal static class MenuTranslations
{
    private static readonly Dictionary<string, string> Verbs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["open"] = "열기",
        ["opennewwindow"] = "새 창에서 열기",
        ["opennewtab"] = "새 탭에서 열기",
        ["openas"] = "다른 앱으로 열기",
        ["runas"] = "관리자 권한으로 실행",
        ["runasuser"] = "다른 사용자로 실행",
        ["edit"] = "편집",
        ["print"] = "인쇄",
        ["cut"] = "잘라내기",
        ["copy"] = "복사",
        ["paste"] = "붙여넣기",
        ["pastelink"] = "바로 가기 붙여넣기",
        ["delete"] = "삭제",
        ["rename"] = "이름 바꾸기",
        ["properties"] = "속성",
        ["link"] = "바로 가기 만들기",
        ["share"] = "공유",
        ["pin_to_start_screen"] = "시작 화면에 고정",
        ["pintohome"] = "즐겨찾기에 고정",
        ["unpinfromhome"] = "즐겨찾기에서 고정 해제",
        ["copyaspath"] = "경로 복사",
        ["find"] = "검색",
        ["refresh"] = "새로 고침",
        ["selectall"] = "모두 선택",
        ["undo"] = "실행 취소",
        ["redo"] = "다시 실행",
        ["format"] = "포맷",
        ["eject"] = "꺼내기",
        ["mount"] = "탑재",
        ["unmount"] = "탑재 해제",
        ["burn"] = "디스크에 굽기",
        ["opencontaining"] = "파일 위치 열기"
    };

    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Open"] = "열기",
        ["Open in new window"] = "새 창에서 열기",
        ["Open in new tab"] = "새 탭에서 열기",
        ["Open with"] = "다른 앱으로 열기",
        ["Choose another app"] = "다른 앱 선택",
        ["Run as administrator"] = "관리자 권한으로 실행",
        ["Cut"] = "잘라내기",
        ["Copy"] = "복사",
        ["Copy as path"] = "경로 복사",
        ["Paste"] = "붙여넣기",
        ["Paste shortcut"] = "바로 가기 붙여넣기",
        ["Delete"] = "삭제",
        ["Rename"] = "이름 바꾸기",
        ["Properties"] = "속성",
        ["Edit"] = "편집",
        ["Print"] = "인쇄",
        ["Share"] = "공유",
        ["Give access to"] = "액세스 권한 부여",
        ["Send to"] = "보내기",
        ["Create shortcut"] = "바로 가기 만들기",
        ["Restore previous versions"] = "이전 버전 복원",
        ["Pin to Quick access"] = "빠른 실행에 고정",
        ["Unpin from Quick access"] = "빠른 실행에서 고정 해제",
        ["Pin to Start"] = "시작 화면에 고정",
        ["Unpin from Start"] = "시작 화면에서 고정 해제",
        ["Pin to taskbar"] = "작업 표시줄에 고정",
        ["Unpin from taskbar"] = "작업 표시줄에서 고정 해제",
        ["New"] = "새로 만들기",
        ["Folder"] = "폴더",
        ["Shortcut"] = "바로 가기",
        ["Text Document"] = "텍스트 문서",
        ["Compressed (zipped) Folder"] = "압축 폴더",
        ["Refresh"] = "새로 고침",
        ["View"] = "보기",
        ["Sort by"] = "정렬 기준",
        ["Group by"] = "그룹화 기준",
        ["Name"] = "이름",
        ["Size"] = "크기",
        ["Item type"] = "항목 유형",
        ["Date modified"] = "수정한 날짜",
        ["Ascending"] = "오름차순",
        ["Descending"] = "내림차순",
        ["More"] = "더 보기",
        ["Undo"] = "실행 취소",
        ["Redo"] = "다시 실행",
        ["Select all"] = "모두 선택",
        ["Open file location"] = "파일 위치 열기"
    };

    internal static string Translate(string plainLabel, string? verb)
    {
        if (verb is not null && Verbs.TryGetValue(verb, out string? translated)) return translated;
        if (Labels.TryGetValue(plainLabel.TrimEnd('.', '…', ' '), out translated))
            return plainLabel.EndsWith("...", StringComparison.Ordinal) || plainLabel.EndsWith("…", StringComparison.Ordinal)
                ? translated + "…" : translated;
        return plainLabel;
    }

    internal static string RemoveMnemonics(string label)
    {
        int tab = label.IndexOf('\t');
        if (tab >= 0) label = label.Substring(0, tab);
        var text = new StringBuilder(label.Length);
        for (int index = 0; index < label.Length; index++)
        {
            if (label[index] == '&')
            {
                if (index + 1 < label.Length && label[index + 1] == '&')
                {
                    text.Append('&');
                    index++;
                }
                continue;
            }
            text.Append(label[index]);
        }
        return text.ToString().Trim();
    }
}
