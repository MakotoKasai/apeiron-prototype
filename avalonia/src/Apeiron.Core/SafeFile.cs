using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Apeiron.Core;

/// <summary>保存の途中の位置。試験で、この位置で止める・失敗させる・外部の変更を割り込ませる。</summary>
public enum SavePoint
{
    WritingTemp,
    TempWritten,
    BeforeReplace,
    /// <summary>置き換えた直後。置き換える前の実物は、まだ退避してある。</summary>
    Swapped,
    Replaced,
    WritingConflict,
    ConflictWritten,
}

/// <summary>正本の置き換えと、競合ファイルの作成。制作記録への書き込みはここだけで行う。</summary>
public static class SafeFile
{
    private const int MaxConflictNumber = 9999;

    /// <summary>
    /// 一時ファイルに書き終え、元のファイルが読み込み時と同じときだけ置き換える。違っていれば、
    /// 外部の変更を元のファイルに残して false を返す。<see cref="SaveLock"/> を取ってから呼ぶ。
    /// </summary>
    /// <remarks>
    /// 一致を確かめてから置き換えるまでの間にも、外部のエディタは書ける。そこで、置き換える瞬間の実物を
    /// 退避し、読み込み時と同じだったと確かめてから捨てる。違っていれば元の場所へ戻す。
    /// </remarks>
    internal static bool TryReplace(string path, byte[] loaded, byte[] updated,
        Action<SavePoint>? at = null)
    {
        var temp = path + ".tmp";
        string? kept;
        try
        {
            using (var stream = Retry(() =>
                   {
                       // 前回の保存が途中で止まったときの残り。リンクだった場合もリンク先には書かない。
                       File.Delete(temp);
                       return Create(temp);
                   }))
                Write(stream, updated, () => at?.Invoke(SavePoint.WritingTemp));
            at?.Invoke(SavePoint.TempWritten);
            kept = Retry(() =>
            {
                // 待ってやり直す間にも外部で変わり得るので、置き換えるたびに確かめる
                if (!IsSame(path, loaded)) return null;
                at?.Invoke(SavePoint.BeforeReplace);
                return Swap(temp, path, loaded, updated);
            });
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
        if (kept is null)
        {
            TryDelete(temp);
            return false;
        }
        at?.Invoke(SavePoint.Swapped);
        if (!DeleteIfSame(kept, loaded))
        {
            PutBack(kept, path, updated);
            return false;
        }
        at?.Invoke(SavePoint.Replaced);
        return true;
    }

    /// <summary>
    /// 置き換えて、それまでの実物を退避した場所を返す。元のファイルがなければ、作らずに null を返す。
    /// 退避先は競合ファイルの一時ファイルの名前にし、途中で止まっても片付けで消されないようにする。
    /// </summary>
    private static string? Swap(string temp, string path, byte[] loaded, byte[] updated)
    {
        var folder = Path.GetDirectoryName(path)!;
        var used = UsedNames(folder);
        var name = KeptName(path, temp, loaded, updated);
        // 同じ名前が残っていたら上書きせず、普通の番号にする（自動では復旧しない）
        if (used.Contains(name)) name = ConflictNames.Next(Path.GetFileName(path), used);
        var kept = Path.Combine(folder, name + ".tmp");
        try
        {
            File.Replace(temp, path, kept, ignoreMetadataErrors: true);
            return kept;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 退避した後で止まったときは、やり直す前に元へ戻す
            if (File.Exists(kept) && !Path.Exists(path)) File.Move(kept, path, overwrite: false);
            if (error is FileNotFoundException && !Path.Exists(path)) return null;
            throw;
        }
    }

    /// <summary>
    /// 退避した旧版の名前。番号を、旧版・新版の中身と一時ファイルの書き込み時刻から計算する。復旧するときに
    /// 計算し直して一致すれば、同じ保存で残った完全な旧版だと分かる。競合ファイルの番号は 1 から順なので、
    /// 39 桁のこの番号と重ならない。
    /// </summary>
    private static string KeptName(string path, string temp, byte[] loaded, byte[] updated)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(SHA256.HashData(loaded));
        hash.AppendData(SHA256.HashData(updated));
        hash.AppendData(BitConverter.GetBytes(File.GetLastWriteTimeUtc(temp).Ticks));
        var number = BinaryPrimitives.ReadUInt128LittleEndian(hash.GetHashAndReset()) | UInt128.One << 127;
        return $"{Path.GetFileNameWithoutExtension(path)}.conflict-{number}.md";
    }

    /// <summary>書き込み中の相手がいないことも確かめて、同じ内容のときだけ消す。</summary>
    private static bool DeleteIfSame(string path, byte[] loaded)
    {
        try
        {
            return Retry(() =>
            {
                // 開いている間は、ほかのアプリは書き込めない
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete);
                var content = new byte[stream.Length];
                stream.ReadExactly(content);
                if (!content.AsSpan().SequenceEqual(loaded)) return false;
                File.Delete(path);
                return true;
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false; // 確かめられないときは、外部の変更があるものとして扱う
        }
    }

    /// <summary>
    /// 退避した外部の変更を元の場所へ戻す。その間にさらに外部で変わっていたら、どちらも消さずに
    /// 一方を競合ファイルとして残す。アプリでの編集内容は、呼び出し側が別に競合ファイルへ書く。
    /// </summary>
    private static void PutBack(string kept, string path, byte[] updated)
    {
        // ここも名前の付け替えだけで行う。相手が書き込み中でも、そのファイルごと元の場所へ戻せる。
        // 途中で止まったときは、次に開くときに、同じ保存の完全な旧版と確かめられた場合だけ戻す。
        // 確かめられなければ、残ったファイルに触れずに知らせる。
        var ours = path + ".tmp";
        if (!IsSame(path, updated) || !TryMove(path, ours))
        {
            Publish(kept, path); // 元の場所には、より新しい外部の変更か削除がある
            return;
        }
        if (!TryMove(kept, path)) Publish(kept, path);
        if (!DeleteIfSame(ours, updated)) Publish(ours, path);
    }

    /// <summary>上書きせずに名前を変える。元がないか、先に同じ名前が作られていたら false を返す。</summary>
    private static bool TryMove(string from, string to)
    {
        try
        {
            return Retry(() =>
            {
                File.Move(from, to, overwrite: false);
                return true;
            });
        }
        catch (IOException) when (!Path.Exists(from) || Path.Exists(to))
        {
            return false;
        }
    }

    /// <summary>
    /// 置き換えの途中で止まって正本の名前だけが消えていたら、退避してある旧版を戻す。OS の置き換えは
    /// 「正本を退避」「一時ファイルを正本に」の順なので、その間で強制終了すると両方が残る。
    /// 戻すのは、<see cref="KeptName"/> で同じ保存の完全な旧版と確かめられたときだけ。それ以外は
    /// どのファイルにも触れず、Recovered を false にして返す。
    /// </summary>
    internal static IReadOnlyList<(string Original, bool Recovered)> RecoverInterrupted(string folder)
    {
        var results = new List<(string, bool)>();
        foreach (var tempName in NamesIn(folder).ToList())
        {
            if (!tempName.EndsWith(".md.tmp", StringComparison.OrdinalIgnoreCase)) continue;
            var original = tempName[..^4];
            var (path, temp) = (Path.Combine(folder, original), Path.Combine(folder, tempName));
            var known = new HashSet<string> { original };
            bool IsKept(string n) => n.EndsWith(".md.tmp", StringComparison.OrdinalIgnoreCase)
                                     && ConflictNames.OriginalOf(n[..^4], known) is not null;
            if (Path.Exists(path) || !NamesIn(folder).Any(IsKept)) continue;
            using var _ = SaveLock.Acquire(path);
            if (Path.Exists(path) || !File.Exists(temp)) continue; // 待つ間に保存が終わった
            // 強制終了の直後は、一時ファイルがまだ閉じ切っていないことがある
            var updated = Retry(() => File.ReadAllBytes(temp));
            var kept = NamesIn(folder).Where(IsKept).FirstOrDefault(n =>
                n[..^4] == KeptName(path, temp, Retry(() => File.ReadAllBytes(Path.Combine(folder, n))), updated));
            if (kept is not null && !TryMove(Path.Combine(folder, kept), path)) continue; // 先に作られていた
            results.Add((original, kept is not null));
        }
        return results;
    }

    /// <summary>
    /// Windows では、ウイルス対策などが書いた直後のファイルを一瞬つかんで失敗することがある。
    /// 共有違反・アクセス拒否と、置き換えの途中の失敗だけを、合計 0.5 秒ほど待ってやり直す。
    /// </summary>
    private static T Retry<T>(Func<T> action)
    {
        const int sharingViolation = unchecked((int)0x80070020);
        const int unableToRemoveReplaced = unchecked((int)0x80070497);
        const int unableToMoveReplacement = unchecked((int)0x80070498);
        const int unableToMoveReplacement2 = unchecked((int)0x80070499);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception error) when (attempt < 10 && OperatingSystem.IsWindows()
                && (error is UnauthorizedAccessException || error.HResult is sharingViolation
                    or unableToRemoveReplaced or unableToMoveReplacement or unableToMoveReplacement2))
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// 編集中の全文を、元と同じフォルダの競合ファイルに新しく書き、その名前を返す。
    /// 既にある競合ファイルと一時ファイルは、上書きも削除もしない。<see cref="SaveLock"/> を取ってから呼ぶ。
    /// </summary>
    internal static string WriteConflict(string path, byte[] content, Action<SavePoint>? at = null)
    {
        var folder = Path.GetDirectoryName(path)!;
        var temp = CreateConflictTemp(folder, Path.GetFileName(path), content, at);
        at?.Invoke(SavePoint.ConflictWritten);
        return Publish(temp, path, Path.GetFileName(temp)[..^4]);
    }

    /// <summary>
    /// 書き終えた一時ファイルに、競合ファイルの正式な名前を付ける。name がなければ空き番号を使う。
    /// </summary>
    private static string Publish(string temp, string path, string? name = null)
    {
        var folder = Path.GetDirectoryName(path)!;
        var original = Path.GetFileName(path);
        name ??= ConflictNames.Next(original, UsedNames(folder));
        for (var attempt = 0; attempt < MaxConflictNumber; attempt++)
        {
            var target = Path.Combine(folder, name);
            try
            {
                Retry(() =>
                {
                    File.Move(temp, target, overwrite: false);
                    return true;
                });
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

    private static string CreateConflictTemp(string folder, string original,
        byte[] content, Action<SavePoint>? at)
    {
        var used = UsedNames(folder);
        for (var attempt = 0; attempt < MaxConflictNumber; attempt++)
        {
            var name = ConflictNames.Next(original, used);
            var temp = Path.Combine(folder, name + ".tmp");
            try
            {
                using (var stream = Create(temp))
                    Write(stream, content, () => at?.Invoke(SavePoint.WritingConflict));
                return temp;
            }
            catch (TempExistsException)
            {
                used.Add(name);
            }
        }
        throw new IOException("競合ファイルの空き番号が見つかりません");
    }

    private sealed class TempExistsException : IOException;

    private static FileStream Create(string path)
    {
        try
        {
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (IOException) when (Path.Exists(path))
        {
            throw new TempExistsException();
        }
    }

    private static void Write(FileStream stream, byte[] content, Action halfway)
    {
        var half = content.Length / 2;
        stream.Write(content, 0, half);
        stream.Flush();
        halfway();
        stream.Write(content, half, content.Length - half);
        stream.Flush(flushToDisk: true);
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

    /// <summary>一時ファイルだけが残っている番号も使用中とみなし、その中身を守る。</summary>
    private static HashSet<string> UsedNames(string folder)
    {
        var used = new HashSet<string>(NamesIn(folder), StringComparer.OrdinalIgnoreCase);
        used.UnionWith(used.Where(n => n.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            .Select(n => n[..^4]).ToList());
        return used;
    }

    private static IEnumerable<string> NamesIn(string folder) =>
        Directory.EnumerateFileSystemEntries(folder).Select(p => Path.GetFileName(p));

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
