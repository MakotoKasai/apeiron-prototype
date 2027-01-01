using System.Text;

namespace Apeiron.Core;

/// <summary>
/// ファイルの文字列と編集欄の文字列の変換。編集欄では改行を LF にそろえ、保存するときに
/// 変えていない行を元の改行へ戻す。
/// </summary>
public static class TextCodec
{
    private const int MaxComparedLines = 5000;
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    public static string Decode(ReadOnlySpan<byte> data)
    {
        try { return Utf8.GetString(data); }
        catch (DecoderFallbackException error)
        {
            throw new RecordException("UTF-8 として読み取れない文字があるため、開けません", error);
        }
    }

    public static byte[] Encode(string text)
    {
        try { return Utf8.GetBytes(text); }
        catch (EncoderFallbackException error)
        {
            throw new RecordException("保存できない文字が含まれています", error);
        }
    }

    public static string ToEditor(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>
    /// 編集後の文字列を、元の改行と末尾の改行の有無に合わせる。足した行の改行は
    /// <paramref name="newline"/>。
    /// </summary>
    public static string FromEditor(string original, string edited, string newline)
    {
        edited = ToEditor(edited);
        var before = Split(original);
        var after = edited.Split('\n');
        var endings = MatchEndings(before, after);

        var result = new StringBuilder(original.Length + edited.Length);
        for (var i = 0; i < after.Length; i++)
        {
            result.Append(after[i]);
            if (i < after.Length - 1)
                result.Append(endings[i] is { Length: > 0 } ending ? ending : newline);
        }
        return result.ToString();
    }

    /// <summary>編集後の各行に対応する、元の改行。対応する行がなければ null。</summary>
    private static string?[] MatchEndings(List<(string Text, string Ending)> before, string[] after)
    {
        var endings = new string?[after.Length];
        if (before.Select(line => line.Ending).Where(e => e != "").Distinct().Count() < 2)
            return endings; // 改行が 1 種類なら、行の対応を調べなくても元に戻る

        int head = 0, tail = 0;
        while (head < before.Count && head < after.Length && before[head].Text == after[head])
        {
            endings[head] = before[head].Ending;
            head++;
        }
        while (tail < before.Count - head && tail < after.Length - head
               && before[^(tail + 1)].Text == after[^(tail + 1)])
        {
            endings[^(tail + 1)] = before[^(tail + 1)].Ending;
            tail++;
        }

        int rows = before.Count - head - tail, columns = after.Length - head - tail;
        if (rows > MaxComparedLines || columns > MaxComparedLines)
            throw new RecordException("改行の種類が混ざった長いノートで、変更箇所が多すぎます。"
                                      + "少しずつ保存してください");
        var common = new int[rows + 1, columns + 1];
        for (var r = rows - 1; r >= 0; r--)
            for (var c = columns - 1; c >= 0; c--)
                common[r, c] = before[head + r].Text == after[head + c]
                    ? common[r + 1, c + 1] + 1
                    : Math.Max(common[r + 1, c], common[r, c + 1]);
        for (int r = 0, c = 0; r < rows && c < columns;)
        {
            if (before[head + r].Text == after[head + c])
                endings[head + c++] = before[head + r++].Ending;
            else if (common[r + 1, c] >= common[r, c + 1]) r++;
            else c++;
        }
        return endings;
    }

    private static List<(string Text, string Ending)> Split(string text)
    {
        var lines = new List<(string, string)>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\r' or '\n')) continue;
            var ending = text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n'
                ? "\r\n" : text[i].ToString();
            lines.Add((text[start..i], ending));
            i += ending.Length - 1;
            start = i + 1;
        }
        lines.Add((text[start..], ""));
        return lines;
    }
}
