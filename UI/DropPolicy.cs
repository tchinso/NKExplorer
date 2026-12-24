using Avalonia.Input;
using NKExplorer.Core;

namespace NKExplorer.UI;

/// <summary>The decision made for one drop, shared by DragOver and Drop.</summary>
internal sealed record DropDecision(bool Allowed, bool Move, string? Target, string? Error = null);

/// <summary>
/// Decides how a dropped set of paths is applied to a target folder: same drive
/// moves, different or mixed drives copy, Ctrl copies, Shift moves, and dropping
/// onto the source itself or its descendant is refused.
/// </summary>
internal static class DropPolicy
{
    internal static DropDecision Decide(IReadOnlyList<string> sourcePaths, string? targetFolder,
        DragDropEffects allowedEffects, bool control, bool shift)
    {
        if (sourcePaths.Count == 0)
            return new DropDecision(false, false, null, "끌어다 놓을 항목이 없습니다.");
        if (string.IsNullOrWhiteSpace(targetFolder))
            return new DropDecision(false, false, null, "대상 폴더를 찾을 수 없습니다.");

        string target;
        try { target = PathPolicy.Normalize(targetFolder); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        { return new DropDecision(false, false, null, "대상 폴더 경로가 올바르지 않습니다."); }

        var sources = new List<string>(sourcePaths.Count);
        foreach (string path in sourcePaths)
        {
            try { sources.Add(PathPolicy.Normalize(path)); }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            { return new DropDecision(false, false, null, "원본 경로가 올바르지 않습니다."); }
        }

        // Ctrl and Shift together mean copy; without modifiers the volume decides.
        bool move;
        if (control) move = false;
        else if (shift) move = true;
        else
        {
            string? targetRoot = PathPolicy.VolumeRoot(target);
            if (targetRoot is null) return new DropDecision(false, false, null, "대상 드라이브를 확인할 수 없습니다.");
            var sourceRoots = new List<string?>(sources.Count);
            foreach (string source in sources) sourceRoots.Add(PathPolicy.VolumeRoot(source));
            if (sourceRoots.Any(root => root is null))
                return new DropDecision(false, false, null, "원본 드라이브를 확인할 수 없습니다.");
            bool sameVolume = sourceRoots.All(root => string.Equals(root, targetRoot, StringComparison.OrdinalIgnoreCase));
            move = sameVolume && PathPolicy.SameVolume(sources[0], target);
        }

        DragDropEffects required = move ? DragDropEffects.Move : DragDropEffects.Copy;
        if ((allowedEffects & required) == 0)
            return new DropDecision(false, false, null, "대상이 이 작업을 허용하지 않습니다.");

        foreach (string source in sources)
        {
            // Equal or descendant targets would recurse into the source itself.
            if (PathPolicy.IsUnderOrEqual(target, source))
                return new DropDecision(false, false, null, "폴더를 자기 자신이나 하위 폴더로 옮길 수 없습니다.");
            if (move && PathPolicy.Parent(source) is { } parent &&
                string.Equals(parent, target, StringComparison.OrdinalIgnoreCase))
                return new DropDecision(false, false, null, "이미 같은 폴더에 있습니다.");
        }

        return new DropDecision(true, move, target);
    }
}
