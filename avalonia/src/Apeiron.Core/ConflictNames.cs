using System.Text.RegularExpressions;

namespace Apeiron.Core;

/// <summary>競合ファイルの名前の規則（shared/schema.md の 2 章）。</summary>
public static partial class ConflictNames
{
    [GeneratedRegex(@"\A(.+)\.conflict-[1-9][0-9]*\.md\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    /// <summary>
    /// 競合ファイルなら元のファイルの名前を返す。元のファイルが同じフォルダにない、番号の書き方が
    /// 違うなど、少しでも規則と違えば通常のファイルとして扱う。
    /// </summary>
    public static string? OriginalOf(string name, IReadOnlySet<string> namesInFolder)
    {
        var match = Pattern().Match(name);
        if (!match.Success) return null;
        var original = match.Groups[1].Value + ".md";
        return namesInFolder.Contains(original) ? original : null;
    }

    /// <summary>1 から順に探した空き番号の名前。Windows に合わせ、大文字と小文字を区別しない。</summary>
    public static string Next(string original, IEnumerable<string> namesInFolder)
    {
        var used = new HashSet<string>(namesInFolder, StringComparer.OrdinalIgnoreCase);
        var stem = original.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            ? original[..^3] : original;
        for (var number = 1; ; number++)
        {
            var name = $"{stem}.conflict-{number}.md";
            if (!used.Contains(name)) return name;
        }
    }
}
