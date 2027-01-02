using System.Security.Cryptography;
using System.Text.Json;

namespace Apeiron.Core;

public enum RecordKind { Memo, Note }

/// <summary>
/// 読み込んだ撮影メモかノート。編集できる部分と、そのまま保つ部分をバイト単位で分けて持つ。
/// </summary>
public sealed class RecordDocument
{
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    private readonly int _editableStart;
    private readonly string _editable;
    private readonly string _newline;
    private readonly bool _endsWithNewline;

    public RecordKind Kind { get; }

    /// <summary>読み込んだときのファイル全体。保存の直前に、外部の変更がないかを比べる。</summary>
    public byte[] Loaded { get; }

    /// <summary>編集欄に出す文字列。撮影メモは本文だけ、ノートは付加情報を含む原文。</summary>
    public string EditorText { get; }

    /// <summary>撮影メモの項目。ノートでは null。</summary>
    public MemoFields? Memo { get; }

    private RecordDocument(RecordKind kind, byte[] data, int editableStart, MemoFields? memo)
    {
        Kind = kind;
        Loaded = data;
        Memo = memo;
        _editableStart = editableStart;
        _editable = TextCodec.Decode(data.AsSpan(editableStart));
        _newline = data.AsSpan().IndexOf("\r\n"u8) >= 0 ? "\r\n" : "\n";
        _endsWithNewline = data.Length > 0 && data[^1] is (byte)'\n' or (byte)'\r';
        EditorText = TextCodec.ToEditor(_editable);
    }

    public static RecordDocument Parse(RecordKind kind, byte[] data)
    {
        if (kind == RecordKind.Note)
            return new RecordDocument(kind, data, data.AsSpan().StartsWith(Bom) ? Bom.Length : 0,
                null);
        var front = FrontMatterLength(data);
        if (front == 0)
            throw new RecordException("先頭の付加情報（--- で囲まれた部分）が見つかりません");
        return new RecordDocument(kind, data, front, MemoFields.Parse(data.AsSpan(0, front)));
    }

    /// <summary>編集後のファイル全体を作る。編集した部分のほかはバイト単位で変えない。</summary>
    public byte[] Build(string editorText)
    {
        editorText = TextCodec.ToEditor(editorText);
        // 末尾の改行の有無は元のファイルに合わせる
        if (!_endsWithNewline) editorText = editorText.TrimEnd('\n');
        var text = TextCodec.FromEditor(_editable, editorText, _newline);
        if (_endsWithNewline && !text.EndsWith('\n') && !text.EndsWith('\r')
            && (text != "" || _editableStart == 0))
            text += _newline;
        // 本文が空で、区切り行の後に改行がないメモ。本文を区切り行につなげない
        if (Kind == RecordKind.Memo && !_endsWithNewline && _editable == "" && text != "")
            text = _newline + text;
        return [.. Loaded.AsSpan(0, _editableStart), .. TextCodec.Encode(text)];
    }

    /// <summary>先頭の付加情報の長さ（区切り行を含む）。なければ 0。</summary>
    public static int FrontMatterLength(ReadOnlySpan<byte> data)
    {
        var position = 0;
        for (var line = 0; position < data.Length; line++)
        {
            var end = data[position..].IndexOf((byte)'\n');
            var next = end < 0 ? data.Length : position + end + 1;
            var content = data[position..next];
            if (content.EndsWith("\n"u8))
                content = content.EndsWith("\r\n"u8) ? content[..^2] : content[..^1];
            var isFence = content.SequenceEqual("---"u8);
            if (line == 0 && (!isFence || end < 0)) return 0;
            if (line > 0 && isFence) return next;
            position = next;
        }
        return 0;
    }
}

/// <summary>撮影メモの付加情報のうち、画面と照合で使う項目。</summary>
public sealed record MemoFields(string Id, string RecordedAt, string PhotoId, string Original)
{
    internal static MemoFields Parse(ReadOnlySpan<byte> front)
    {
        var text = TextCodec.Decode(front);
        if (Field(text, "kind") != "shooting_memo")
            throw new RecordException("撮影メモではありません");
        var original = Field(text, "original");
        var hash = Convert.ToHexStringLower(SHA256.HashData(TextCodec.Encode(original)));
        if (hash != Field(text, "original_sha256"))
            throw new RecordException("取り込み時の原文と照合値が一致しません");
        return new MemoFields(Field(text, "id"), Field(text, "recorded_at"),
            Field(text, "photo_id"), original);
    }

    private static string Field(string front, string key)
    {
        var lines = front.Split('\n').Where(l => l.StartsWith(key + ": \"", StringComparison.Ordinal))
            .ToList();
        if (lines.Count != 1) throw new RecordException($"項目 {key} がちょうど 1 つ必要です");
        try
        {
            return JsonSerializer.Deserialize<string>(lines[0][(key.Length + 2)..].TrimEnd('\r'))!;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw new RecordException($"項目 {key} を読み取れません", error);
        }
    }
}
