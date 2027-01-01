namespace Apeiron.Core;

/// <summary>保存の途中の位置。試験で、この位置で止める・失敗させる・外部の変更を割り込ませる。</summary>
public enum SavePoint
{
    WritingTemp,
    TempWritten,
    BeforeReplace,
    Replaced,
    WritingConflict,
    ConflictWritten,
}

/// <summary>正本の置き換えと、競合ファイルの作成。制作記録への書き込みはここだけで行う。</summary>
public static class SafeFile
{
    private const int MaxConflictNumber = 9999;

    /// <summary>
    /// 一時ファイルに書き終え、元のファイルが読み込み時と同じときだけ置き換える。
    /// 違っていれば元のファイルに触れず false を返す。
    /// </summary>
    public static bool TryReplace(string path, byte[] loaded, byte[] updated,
        Action<SavePoint>? at = null)
    {
        var temp = path + ".tmp";
        // 前回の保存が途中で止まったときの残り。リンクだった場合もリンク先には書かない。
        File.Delete(temp);
        try
        {
            WriteNew(temp, updated, () => at?.Invoke(SavePoint.WritingTemp));
            at?.Invoke(SavePoint.TempWritten);
            if (!IsSame(path, loaded))
            {
                File.Delete(temp);
                return false;
            }
            at?.Invoke(SavePoint.BeforeReplace);
            File.Move(temp, path, overwrite: true);
        }
        catch (TempExistsException)
        {
            throw; // ほかの処理が作った一時ファイルなので消さない
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
        at?.Invoke(SavePoint.Replaced);
        return true;
    }

    /// <summary>
    /// 編集中の全文を、元と同じフォルダの競合ファイルに新しく書き、その名前を返す。
    /// 既にある競合ファイルと一時ファイルは、上書きも削除もしない。
    /// </summary>
    public static string WriteConflict(string path, byte[] content, Action<SavePoint>? at = null)
    {
        var folder = Path.GetDirectoryName(path)!;
        var original = Path.GetFileName(path);
        var (name, temp) = CreateConflictTemp(folder, original, content, at);
        at?.Invoke(SavePoint.ConflictWritten);

        for (var attempt = 0; attempt < MaxConflictNumber; attempt++)
        {
            var target = Path.Combine(folder, name);
            try
            {
                File.Move(temp, target, overwrite: false);
                return name;
            }
            catch (IOException) when (Path.Exists(target))
            {
                // 確定する直前に同じ名前が使われた。書き終えた一時ファイルのまま次の番号を探す。
                name = ConflictNames.Next(original, NamesIn(folder));
            }
        }
        throw new IOException("競合ファイルの空き番号が見つかりません");
    }

    private static (string Name, string Temp) CreateConflictTemp(string folder, string original,
        byte[] content, Action<SavePoint>? at)
    {
        // 一時ファイルだけが残っている番号も使用中とみなし、その中身を守る。
        var used = new HashSet<string>(NamesIn(folder), StringComparer.OrdinalIgnoreCase);
        used.UnionWith(used.Where(n => n.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            .Select(n => n[..^4]).ToList());
        for (var attempt = 0; attempt < MaxConflictNumber; attempt++)
        {
            var name = ConflictNames.Next(original, used);
            var temp = Path.Combine(folder, name + ".tmp");
            try
            {
                WriteNew(temp, content, () => at?.Invoke(SavePoint.WritingConflict));
                return (name, temp);
            }
            catch (TempExistsException)
            {
                used.Add(name);
            }
        }
        throw new IOException("競合ファイルの空き番号が見つかりません");
    }

    private sealed class TempExistsException : IOException;

    private static void WriteNew(string path, byte[] content, Action halfway)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (IOException) when (Path.Exists(path))
        {
            throw new TempExistsException();
        }
        using (stream)
        {
            var half = content.Length / 2;
            stream.Write(content, 0, half);
            stream.Flush();
            halfway();
            stream.Write(content, half, content.Length - half);
            stream.Flush(flushToDisk: true);
        }
    }

    private static bool IsSame(string path, byte[] loaded)
    {
        try
        {
            return File.ReadAllBytes(path).AsSpan().SequenceEqual(loaded);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false; // 外部で削除された場合も、外部の変更として扱う
        }
    }

    private static IEnumerable<string> NamesIn(string folder) =>
        Directory.EnumerateFileSystemEntries(folder).Select(p => Path.GetFileName(p));

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
