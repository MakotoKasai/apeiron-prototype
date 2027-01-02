using Avalonia.Controls;

namespace Apeiron.App;

/// <summary>選択範囲にかかる行を、Markdown の引用にする（K05）。改行は編集欄の中の LF だけを扱う。</summary>
internal static class QuoteLines
{
    /// <summary>
    /// 引用にする行の範囲（最後の改行を含まない）と、置き換える文字。選択の終わりが行の先頭なら、
    /// その行は含めない。空行には「>」だけを付け、既にある引用は 1 段深くする。
    /// </summary>
    internal static (int Start, int End, string Quoted) Of(string text, int start, int end)
    {
        var first = text.AsSpan(0, start).LastIndexOf('\n') + 1;
        var rest = text.AsSpan(end).IndexOf('\n');
        var last = text[end - 1] == '\n' ? end - 1 : rest < 0 ? text.Length : end + rest;
        return (first, last, string.Join("\n", text[first..last].Split('\n').Select(l => l == "" ? ">" : "> " + l)));
    }

    /// <summary>編集欄の選択範囲を引用にする。できなければ、作者に見せる理由を返す。</summary>
    public static string? Apply(TextBox editor)
    {
        var text = editor.Text ?? "";
        var (start, end) = (Math.Min(editor.SelectionStart, editor.SelectionEnd),
            Math.Max(editor.SelectionStart, editor.SelectionEnd));
        if (start == end) return "引用にする文章を選んでください";
        if (start < NotePreview.FrontMatterLength(text)) return "先頭の付加情報は引用にできません。本文だけを選んでください";
        var (first, last, quoted) = Of(text, start, end);
        // 1 回で置き換え、1 回の取り消しで戻るようにする
        (editor.SelectionStart, editor.SelectionEnd) = (first, last);
        editor.SelectedText = quoted;
        (editor.SelectionStart, editor.SelectionEnd) = (first, first + quoted.Length);
        return null;
    }
}
