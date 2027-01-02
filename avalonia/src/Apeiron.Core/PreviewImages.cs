namespace Apeiron.Core;

/// <summary>
/// ノートのプレビューで自動表示してよい画像だけを読む（shared/schema.md の 6 章）。
/// 許可しない参照では、ファイルの有無も確かめない。
/// </summary>
public sealed class PreviewImages(string workspaceRoot, Func<string, byte[]>? read = null)
{
    private const long MaxBytes = 50_000_000;
    private readonly Func<string, byte[]> _read = read ?? ReadFile;

    /// <returns>画像の内容と、表示しない場合の理由。どちらか一方だけが null ではない。</returns>
    public (byte[]? Data, string? Refusal) Load(string noteFolder, string reference)
    {
        var relative = Resolve(noteFolder, reference);
        if (relative is null)
            return (null, "作業フォルダの previews/ の外を指すため、読み込みません");
        try
        {
            var path = PathGuard.ResolveInside(workspaceRoot, "previews", relative);
            return path is null
                ? (null, "リンク先が previews/ の外のため、読み込みません")
                : (_read(path), null);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, "写真が見つかりません。previews/ にこの名前のファイルがありません");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
        {
            return (null, "画像を読み取れません");
        }
    }

    /// <summary>文字列だけで判定し、許可するなら previews/ から見た相対パスを返す。</summary>
    public static string? Resolve(string noteFolder, string reference)
    {
        var path = Uri.UnescapeDataString(reference);
        if (path == "" || path.StartsWith('/') || path.AsSpan().IndexOfAny("\\:\0") >= 0)
            return null;
        var parts = new List<string>();
        foreach (var part in $"{noteFolder}/{path}".Split('/'))
        {
            if (part is "" or ".") continue;
            if (part != "..") parts.Add(part);
            else if (parts.Count == 0) return null;
            else parts.RemoveAt(parts.Count - 1);
        }
        return parts.Count >= 2 && parts[0] == "previews" ? string.Join('/', parts.Skip(1)) : null;
    }

    private static byte[] ReadFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > MaxBytes) throw new IOException("画像が大きすぎます");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }
}
