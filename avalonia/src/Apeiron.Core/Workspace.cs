using System.Text;
using System.Text.Json;
using IOPath = System.IO.Path;

namespace Apeiron.Core;

public sealed record RecordFile(RecordKind Kind, string Name)
{
    public string Folder => Kind == RecordKind.Memo ? "memos" : "notes";

    /// <summary>作業フォルダから見た場所。ノートはこれで見分ける。</summary>
    public string RelativePath => $"{Folder}/{Name}";
}

/// <summary>
/// 写真のファイル。大きさと更新日時（UTC の刻み）も比べるので、同じ場所で差し替えられた写真は別の写真になる。
/// </summary>
public sealed record Photo(string FileName, string Path, long Size, long Modified, string? Id)
{
    /// <summary>画面に出す名前。拡張子を除いたファイル名。</summary>
    public string DisplayName => IOPath.GetFileNameWithoutExtension(FileName);
}

public sealed record MemoEntry(RecordFile File, MemoFields Fields, string Body);

/// <summary>正本を読んだ結果。Warnings は、残っている競合ファイルなど作者に知らせること。</summary>
public sealed record WorkspaceContents(IReadOnlyList<Photo> Photos, IReadOnlyList<MemoEntry> Memos,
    IReadOnlyList<RecordFile> Notes, IReadOnlyList<string> Warnings);

/// <summary>アプリで開く作業フォルダ。読み書きする場所をこの中に限る。</summary>
public sealed class Workspace
{
    private const string Marker = ".apeiron-test-area.json";

    /// <summary>
    /// 試験データとして用意した記録の名前（shared/test-data/area.py と同じ）。元のファイルが外部で
    /// 削除されていても、その競合ファイルを見分けるために使う。
    /// </summary>
    public static readonly string[] KnownRecords =
    [
        "memos/20270101_1430_a1000000.md", "memos/20270101_1432_b1000000.md",
        "notes/sample.md", "notes/sample-crlf.md", "notes/external-refs.md",
    ];

    private readonly List<string> _openWarnings = [];

    public string Root { get; }

    /// <summary>開いている写真のフォルダ。読むだけで、ここには何も書かない。</summary>
    public string PhotoFolder { get; private set; }
    public PreviewImages Previews { get; }

    /// <summary>試験領域の中の、代用画像（.jpg）のフォルダ。ほかのフォルダでは RAW だけを扱う。</summary>
    private string SamplePhotos { get; }

    private Workspace(string root)
    {
        Root = root;
        PhotoFolder = SamplePhotos = IOPath.GetFullPath(IOPath.Combine(root, "..", "photos"));
        Previews = new PreviewImages(root);
    }

    /// <summary>
    /// 架空データの試験領域のうち、Avalonia 用の作業フォルダだけを開く。
    /// Tauri 用の領域や、実際の制作記録のフォルダは開かない。
    /// </summary>
    public static Workspace Open(string folder)
    {
        RefuseShared(folder);
        var root = IOPath.TrimEndingDirectorySeparator(IOPath.GetFullPath(folder));
        var candidate = IOPath.GetDirectoryName(root);
        var area = IOPath.GetDirectoryName(candidate);
        if (area is null || IOPath.GetFileName(root) != "workspace"
                         || IOPath.GetFileName(candidate) != "avalonia"
                         || !File.Exists(IOPath.Combine(area, Marker)))
            throw new RecordException("Avalonia 用の試験データが見つかりません。"
                + "prepare で作った avalonia/workspace を指定してください");
        if (PathGuard.HasLink(area, "avalonia/workspace") || PathGuard.HasLink(area, "avalonia/photos"))
            throw new RecordException("試験領域の中にリンクがあるため、開けません");
        var workspace = new Workspace(root);
        workspace.RecoverInterrupted();
        workspace.OpenRecordedPhotos();
        return workspace;
    }

    private static void RefuseShared(string folder)
    {
        if (folder.StartsWith(@"\\", StringComparison.Ordinal)
            || folder.StartsWith("//", StringComparison.Ordinal))
            throw new RecordException("共有フォルダは開けません。この PC の中の場所を指定してください");
    }

    /// <summary>撮影フォルダを開く。代用画像のフォルダ以外では、直下の RAW（.arw）だけを扱う。</summary>
    public void OpenPhotos(string folder)
    {
        RefuseShared(folder);
        var path = FullPath(folder);
        if (path == Root || path.StartsWith(Root + IOPath.DirectorySeparatorChar, PathComparison))
            throw new RecordException("作業フォルダの中は、写真のフォルダとして開けません");
        if (!Directory.Exists(path)) throw new RecordException("写真のフォルダが見つかりません");
        PhotoFolder = path;
    }

    /// <summary>写真の情報がどれも同じフォルダを指していれば、そこを最初に開く。</summary>
    private void OpenRecordedPhotos()
    {
        var folders = ReadPhotoSources([]).Select(s => s.Folder)
            .Distinct(StringComparer.FromComparison(PathComparison)).ToList();
        if (folders.Count != 1 || string.Equals(folders[0], SamplePhotos, PathComparison)) return;
        try { OpenPhotos(folders[0]); }
        catch (RecordException error) { _openWarnings.Add($"記録にある写真のフォルダを開けません。{error.Message}"); }
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private string FullPath(string folder) =>
        IOPath.TrimEndingDirectorySeparator(IOPath.GetFullPath(folder, Root));

    public static bool IsRaw(string fileName) => fileName.EndsWith(".arw", StringComparison.OrdinalIgnoreCase);

    private void RecoverInterrupted()
    {
        foreach (var folder in new[] { "memos", "notes" })
        {
            if (PathGuard.HasLink(Root, folder)) continue; // 読むときに知らせる
            try
            {
                _openWarnings.AddRange(SafeFile.RecoverInterrupted(IOPath.Combine(Root, folder))
                    .Select(r => r.Recovered
                        ? $"保存の途中で止まっていた記録を、保存する前の内容で元に戻しました：{folder}/{r.Original}"
                        : $"{folder}/{r.Original} が見つからず、保存の途中で残った一時ファイルがあります。元の内容と"
                          + "確かめられないため、自動では戻していません。下の一時ファイルを確かめてください"));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _openWarnings.Add($"{folder}/ に、保存の途中で止まった記録が残っている可能性があります");
            }
        }
    }

    public RecordDocument Read(RecordFile file)
    {
        if (PathGuard.HasLink(Root, file.RelativePath))
            throw new RecordException("リンクのため、開けません");
        try
        {
            return RecordDocument.Parse(file.Kind, File.ReadAllBytes(Resolve(file)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new RecordException("ファイルを読み取れません", error);
        }
    }

    internal string PathForWriting(RecordFile file) => PathGuard.HasLink(Root, file.RelativePath)
        ? throw new RecordException("リンクのため、書き込みません")
        : Resolve(file);

    private string Resolve(RecordFile file) =>
        IOPath.Combine(Root, file.Folder, file.Name);

    /// <summary>正本をすべて読む。読めない記録は除き、理由を Warnings に入れて続ける。</summary>
    public WorkspaceContents Scan()
    {
        var warnings = new List<string>(_openWarnings);
        var photos = ScanPhotos(warnings);
        var memos = new List<MemoEntry>();
        foreach (var file in ScanRecords(RecordKind.Memo, warnings))
        {
            try
            {
                var document = Read(file);
                memos.Add(new MemoEntry(file, document.Memo!, document.EditorText));
                if (photos.All(p => p.Id != document.Memo!.PhotoId))
                    warnings.Add($"写真が見つからないメモ：{file.RelativePath}");
            }
            catch (RecordException error)
            {
                warnings.Add($"読めないメモ：{file.RelativePath}（{error.Message}）");
            }
        }
        memos.Sort((a, b) => string.CompareOrdinal(a.File.Name, b.File.Name));
        return new WorkspaceContents(photos, memos, ScanRecords(RecordKind.Note, warnings), warnings);
    }

    /// <summary>通常の記録だけを返す。競合ファイルと一時ファイルは除き、残っていることを知らせる。</summary>
    private List<RecordFile> ScanRecords(RecordKind kind, List<string> warnings)
    {
        var folder = new RecordFile(kind, "").Folder;
        if (PathGuard.HasLink(Root, folder))
        {
            warnings.Add($"{folder}/ がリンクのため、読みません");
            return [];
        }
        var names = NamesIn(IOPath.Combine(Root, folder), warnings, folder);
        var originals = names.Concat(KnownRecords.Where(r => r.StartsWith(folder + "/", StringComparison.Ordinal))
            .Select(r => r[(folder.Length + 1)..])).ToHashSet(StringComparer.Ordinal);
        var records = new List<RecordFile>();
        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            if (name.EndsWith(".md.tmp", StringComparison.OrdinalIgnoreCase))
                warnings.Add($"保存の途中で残った一時ファイル：{folder}/{name}");
            else if (ConflictNames.OriginalOf(name, originals) is { } original)
                warnings.Add($"競合ファイル：{folder}/{name}（元は {original}）");
            else if (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                records.Add(new RecordFile(kind, name));
        }
        return records;
    }

    private static HashSet<string> NamesIn(string folder, List<string> warnings, string label)
    {
        try
        {
            return Directory.EnumerateFiles(folder).Select(p => IOPath.GetFileName(p))
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"{label}/ を読み取れません");
            return [];
        }
    }

    private List<Photo> ScanPhotos(List<string> warnings)
    {
        var ids = new Dictionary<(string, long), string>();
        foreach (var source in ReadPhotoSources(warnings))
            if (string.Equals(source.Folder, PhotoFolder, PathComparison))
                ids[(source.Name, source.Size)] = source.Id;

        var sample = string.Equals(PhotoFolder, SamplePhotos, PathComparison);
        var photos = new List<Photo>();
        try
        {
            foreach (var file in new DirectoryInfo(PhotoFolder).EnumerateFiles())
                if (sample ? file.Name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) : IsRaw(file.Name))
                    photos.Add(new Photo(file.Name, file.FullName, file.Length, file.LastWriteTimeUtc.Ticks,
                        ids.GetValueOrDefault((file.Name, file.Length))));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            warnings.Add("写真のフォルダを読み取れません");
            return [];
        }
        photos.Sort((a, b) => ComparePhotoNames(a.FileName, b.FileName));
        return photos;
    }

    private sealed record PhotoSource(string Id, string Folder, string Name, long Size);

    /// <summary>写真の管理情報。フォルダ・名前・大きさがすべて合う写真だけに対応付ける。</summary>
    private List<PhotoSource> ReadPhotoSources(List<string> warnings)
    {
        var sources = new List<PhotoSource>();
        if (PathGuard.HasLink(Root, "photos"))
        {
            warnings.Add("photos/ がリンクのため、読みません");
            return sources;
        }
        var folder = IOPath.Combine(Root, "photos");
        foreach (var name in NamesIn(folder, warnings, "photos").Order(StringComparer.Ordinal))
        {
            if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllBytes(IOPath.Combine(folder, name)));
                var source = json.RootElement.GetProperty("source");
                var location = source.GetProperty("folder").GetString()!;
                RefuseShared(location);
                sources.Add(new PhotoSource(json.RootElement.GetProperty("id").GetString()!, FullPath(location),
                    source.GetProperty("file_name").GetString()!, source.GetProperty("size").GetInt64()));
            }
            catch (Exception error) when (error is JsonException or KeyNotFoundException
                or InvalidOperationException or FormatException or RecordException or ArgumentException
                or IOException or UnauthorizedAccessException)
            {
                warnings.Add($"読めない写真の情報：photos/{name}");
            }
        }
        return sources;
    }

    /// <summary>両候補共通の並び順（shared/schema.md の 3 章）。</summary>
    public static int ComparePhotoNames(string a, string b)
    {
        var upper = Bytes(Upper(a)).AsSpan().SequenceCompareTo(Bytes(Upper(b)));
        return upper != 0 ? upper : Bytes(a).AsSpan().SequenceCompareTo(Bytes(b));

        static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);
        static string Upper(string s) =>
            string.Concat(s.Select(c => c is >= 'a' and <= 'z' ? (char)(c - 32) : c));
    }
}
