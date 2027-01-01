using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Apeiron.Core;

/// <summary>画面に出す JPEG。Orientation が null なら、向きは JPEG の中の情報に従う。</summary>
public sealed record PhotoJpeg(byte[] Data, int? Orientation);

/// <summary>RAW から取り出した JPEG の控え。名前・大きさ・更新日時が同じ RAW にだけ使う。</summary>
public sealed record CachedPreview(string Path, long Size, long Modified, string Hash, int Orientation);

/// <summary>
/// 写真のファイルから、画面に出す JPEG を読む。写真のフォルダは読み取り専用で開き、何も作らない。
/// RAW から取り出した JPEG は加工せずに .apeiron/cache/ へ置き、次からはそれを使う。
/// 複数のスレッドから同時に呼んでよい。
/// </summary>
public sealed class PhotoFiles
{
    private const string Folder = ".apeiron/cache";

    private readonly Workspace _workspace;
    private readonly RecordIndex _index;
    private readonly ConcurrentDictionary<string, CachedPreview> _known = new();
    private readonly Lock _writing = new();

    /// <summary>控えを書けなかったとき true。表示はそのまま続けられる。</summary>
    public bool CacheFailed { get; private set; }

    public PhotoFiles(Workspace workspace)
    {
        _workspace = workspace;
        _index = new RecordIndex(workspace);
        foreach (var preview in _index.ReadPreviews()) _known[preview.Path] = preview;
    }

    /// <exception cref="InvalidDataException">RAW として読めないか、決めた大きさの画像がない。</exception>
    public PhotoJpeg Read(Photo photo)
    {
        if (!Workspace.IsRaw(photo.FileName)) return new PhotoJpeg(ReadAll(photo.Path), null);

        // 大きさと更新日時を先に取る。読む間に RAW が変わったら、次は控えを使わずに読み直す
        var info = new FileInfo(photo.Path);
        var (size, modified) = (info.Length, info.LastWriteTimeUtc.Ticks);
        if (_known.TryGetValue(photo.Path, out var known) && (known.Size, known.Modified) == (size, modified)
            && ReadCache(known.Hash) is { } cached)
            return new PhotoJpeg(cached, known.Orientation);

        using var file = Open(photo.Path);
        var jpeg = ArwPreview.Extract(file);
        Keep(new CachedPreview(photo.Path, size, modified,
            Convert.ToHexStringLower(SHA256.HashData(jpeg.Data)), jpeg.Orientation), jpeg.Data);
        return new PhotoJpeg(jpeg.Data, jpeg.Orientation);
    }

    private string PathOf(string hash) => Path.Combine(_workspace.Root, ".apeiron", "cache", hash + ".jpg");

    private byte[]? ReadCache(string hash)
    {
        try
        {
            if (PathGuard.HasLink(_workspace.Root, $"{Folder}/{hash}.jpg")) return null;
            var data = ReadAll(PathOf(hash));
            return Convert.ToHexStringLower(SHA256.HashData(data)) == hash ? data : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null; // 消えた控えは RAW から作り直せる
        }
    }

    private void Keep(CachedPreview preview, byte[] data)
    {
        lock (_writing)
        {
            try
            {
                if (ReadCache(preview.Hash) is null)
                {
                    if (PathGuard.HasLink(_workspace.Root, $"{Folder}/{preview.Hash}.jpg"))
                        throw new IOException("キャッシュの置き場所がリンクです");
                    var path = PathOf(preview.Hash);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    WriteNew(path, data);
                }
                _index.WritePreview(preview);
                _known[preview.Path] = preview;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or RecordException)
            {
                CacheFailed = true;
            }
        }
    }

    /// <summary>
    /// 一時ファイルに書き終えてから名前を付ける。一時ファイルが既にあれば、リンクでも通常のファイルでも、
    /// たどらず、上書きも削除もせずに失敗する。
    /// </summary>
    private void WriteNew(string path, byte[] data)
    {
        var temp = path + ".tmp";
        // Windows の新規作成はリンク先がないリンクをたどるので、作る前にも確かめる
        if (PathGuard.HasLink(_workspace.Root, $"{Folder}/{Path.GetFileName(temp)}"))
            throw new IOException("キャッシュの一時ファイルがリンクです");
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            try { file.Write(data); }
            catch
            {
                file.Dispose();
                File.Delete(temp); // ここで作ったものだけを片付ける
                throw;
            }
        }
        try { File.Move(temp, path, overwrite: true); }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    private static byte[] ReadAll(string path)
    {
        using var file = Open(path);
        var data = new byte[file.Length];
        file.ReadExactly(data);
        return data;
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete);
}
