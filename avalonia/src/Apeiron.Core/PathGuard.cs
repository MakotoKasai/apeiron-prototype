namespace Apeiron.Core;

/// <summary>シンボリックリンクとジャンクションをたどって、決めた場所の外へ出ないようにする。</summary>
public static class PathGuard
{
    private const int MaxLinks = 32;

    /// <summary>root から見た相対パスの途中に、リンクが 1 つもないかを調べる。</summary>
    public static bool HasLink(string root, string relative)
    {
        var path = root;
        foreach (var part in relative.Split('/'))
        {
            path = Path.Combine(path, part);
            if (LinkTarget(path) is not null) return true;
        }
        return false;
    }

    /// <summary>
    /// root/folder/relative のリンクを解決した実際の場所を返す。root/folder の外へ出るなら null。
    /// リンク先は 1 段ずつ文字列で確かめ、共有パスには接続しない。
    /// </summary>
    public static string? ResolveInside(string root, string folder, string relative)
    {
        if (LinkTarget(Path.Combine(root, folder)) is not null) return null;
        var allowed = Path.Combine(Path.GetFullPath(root), folder) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var current = allowed.TrimEnd(Path.DirectorySeparatorChar);
        var rest = new Stack<string>(relative.Split('/').Reverse());
        for (var links = 0; rest.TryPop(out var part);)
        {
            var next = Path.GetFullPath(Path.Combine(current, part));
            if (!next.StartsWith(allowed, comparison)) return null;
            if (LinkTarget(next) is not { } target)
            {
                current = next;
                continue;
            }
            if (++links > MaxLinks) return null;
            target = Path.GetFullPath(StripDevicePrefix(target), current);
            if (!target.StartsWith(allowed, comparison)) return null;
            // リンク先の途中にもリンクがあり得るので、許可した場所から調べ直す
            foreach (var piece in target[allowed.Length..]
                         .Split(Path.DirectorySeparatorChar).Reverse())
                rest.Push(piece);
            current = allowed.TrimEnd(Path.DirectorySeparatorChar);
        }
        return current;
    }

    private static string? LinkTarget(string path) => new FileInfo(path).LinkTarget;

    private static string StripDevicePrefix(string target) =>
        target.StartsWith(@"\\?\", StringComparison.Ordinal)
        && !target.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? target[4..] : target;
}
