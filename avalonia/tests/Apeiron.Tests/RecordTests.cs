using System.Text;
using Apeiron.Core;
using Microsoft.Data.Sqlite;

namespace Apeiron.Tests;

/// <summary>G02（原文の保持）と、正本・索引の読み方。</summary>
public class RecordTests
{
    private const string Paragraph = "光の入る範囲を変えた。";

    private static RecordFile Note(string name) => new(RecordKind.Note, name);

    private static void Edit(TestArea area, RecordFile file, Func<string, string> change)
    {
        var session = new EditSession(area.Open(), file);
        session.Text = change(session.Text);
        Assert.Equal(SaveStatus.Saved, session.Save().Status);
        Assert.False(session.IsDirty);
    }

    [Theory]
    [InlineData("sample.md", "\n")]
    [InlineData("sample-crlf.md", "\r\n")]
    public void 段落だけを編集するとほかはバイト単位で一致する(string name, string newline)
    {
        using var area = new TestArea();
        var before = area.Text($"notes/{name}");
        Edit(area, Note(name), t => t.Replace(Paragraph, "## 理由\n- 窓の光\n- 影の形"));
        var expected = before.Replace(Paragraph, $"## 理由{newline}- 窓の光{newline}- 影の形");
        Assert.Equal(Encoding.UTF8.GetBytes(expected), area.Bytes($"notes/{name}"));
    }

    [Fact]
    public void P03とG02の操作の後に_索引を消して作り直しても_共通の照合に合格する()
    {
        using var area = new TestArea();
        Edit(area, new RecordFile(RecordKind.Memo, TestArea.MemoA), _ => "窓の光\n");
        var (code, output) = area.Verify("p03");
        Assert.True(code == 0, output);

        Edit(area, Note("sample.md"), t => t.Replace(Paragraph, "窓の光を選んだ。"));
        Edit(area, Note("sample-crlf.md"), t => t.Replace(Paragraph, "影を残した。\n二行目"));
        var workspace = area.Open();
        var index = new RecordIndex(workspace);
        index.Rebuild(workspace.Scan());
        Directory.Delete(area.PathOf(".apeiron/database"), recursive: true);
        index.Rebuild(workspace.Scan());
        Assert.Equal(TestArea.MemoA,
            Assert.Single(index.MemosOf("a0000000-0000-4000-8000-00000000000a")).Name);
        (code, output) = area.Verify("p05");
        Assert.True(code == 0, output);
        (code, output) = area.Run("clean");
        Assert.True(code == 0, output); // 想定外の名前のファイルを作っていない
    }

    [Theory]
    [InlineData("a\r\nb\nc\rd", "a\nX\nb\nc\nd", "a\r\nX\r\nb\nc\rd")] // 改行が混ざったファイル
    [InlineData("a\r\nb\nc\r\n", "a\nc\n", "a\r\nc\r\n")]
    [InlineData("a\nb\r\nc\nd\r\n", "1\nb\nc\n2\n", "1\r\nb\r\nc\n2\r\n")] // 離れた 2 か所の変更
    [InlineData("a\nb", "a\nb\n\n", "a\nb")]       // 末尾に改行がないファイル
    [InlineData("a\nb\n", "a\nb2", "a\nb2\n")]    // 末尾に改行があるファイル
    [InlineData("a\nb", "a\nb\nc", "a\nb\nc")]
    public void 改行の種類と末尾の改行を保つ(string before, string edited, string expected)
    {
        var document = RecordDocument.Parse(RecordKind.Note, Encoding.UTF8.GetBytes(before));
        Assert.Equal(expected, Encoding.UTF8.GetString(document.Build(edited)));
        Assert.Equal(document.Loaded, document.Build(document.EditorText));
    }

    [Fact]
    public void BOMと本文中の区切り線を保つ()
    {
        byte[] data = [0xEF, 0xBB, 0xBF, .. "---\na: 1\n---\n本文\n---\n"u8];
        var document = RecordDocument.Parse(RecordKind.Note, data);
        Assert.Equal("---\na: 1\n---\n本文\n---\n", document.EditorText);
        Assert.Equal(data, document.Build(document.EditorText));
    }

    [Fact]
    public void 区切り行で終わるメモに本文を足しても区切り行につながらない()
    {
        using var area = new TestArea();
        var bytes = area.Bytes($"memos/{TestArea.MemoA}");
        var front = bytes.AsSpan(0, RecordDocument.FrontMatterLength(bytes))[..^1].ToArray();
        var document = RecordDocument.Parse(RecordKind.Memo, front);
        Assert.Equal([.. front, .. "\n窓の光"u8], document.Build("窓の光"));
        Assert.Equal(front, document.Build(""));
    }

    [Fact]
    public void UTF8ではないファイルと照合値が違うメモは開かず_ファイルも変えない()
    {
        using var area = new TestArea();
        File.WriteAllBytes(area.PathOf("notes/sjis.md"), [0x8C, 0xF5]);
        var path = area.PathOf($"memos/{TestArea.MemoA}");
        File.WriteAllText(path, File.ReadAllText(path).Replace("original: \"窓", "original: \"扉"));
        var before = File.ReadAllBytes(path);
        var workspace = area.Open();
        Assert.Throws<RecordException>(() => new EditSession(workspace, Note("sjis.md")));
        Assert.Throws<RecordException>(
            () => new EditSession(workspace, new RecordFile(RecordKind.Memo, TestArea.MemoA)));
        Assert.Contains(workspace.Scan().Warnings, w => w.Contains(TestArea.MemoA));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void 競合ファイルを件数と索引から除き_似た名前は通常のファイルとして扱う()
    {
        using var area = new TestArea();
        var memo = area.PathOf($"memos/{TestArea.MemoB}");
        File.Copy(memo, memo.Replace(".md", ".conflict-1.md"));
        File.Copy(memo, memo.Replace(".md", ".conflict-01.md"));
        File.WriteAllText(area.PathOf("notes/sample.conflict-2.md"), "編集中");
        File.WriteAllText(area.PathOf("notes/sample-conflict-1.md"), "通常");
        File.WriteAllText(area.PathOf("notes/missing.conflict-1.md"), "通常");

        var workspace = area.Open();
        var contents = workspace.Scan();
        Assert.Equal([TestArea.MemoA, TestArea.MemoB.Replace(".md", ".conflict-01.md"), TestArea.MemoB],
            contents.Memos.Select(m => m.File.Name));
        Assert.Equal(["missing.conflict-1.md", "sample-conflict-1.md", "sample-crlf.md", "sample.md"],
            contents.Notes.Select(n => n.Name));
        Assert.Equal(2, contents.Warnings.Count(w => w.StartsWith("競合ファイル")));
        var index = new RecordIndex(workspace);
        index.Rebuild(contents);
        Assert.Equal(2, index.MemosOf("b0000000-0000-4000-8000-00000000000b").Count);
    }

    [Fact]
    public void 壊れた索引は捨てて作り直す()
    {
        using var area = new TestArea();
        Directory.CreateDirectory(area.PathOf(".apeiron/database"));
        File.WriteAllText(area.PathOf(".apeiron/database/index.sqlite3"), new string('x', 5000));
        var workspace = area.Open();
        var index = new RecordIndex(workspace);
        index.Rebuild(workspace.Scan());
        Assert.Single(index.MemosOf("a0000000-0000-4000-8000-00000000000a"));
    }

    [Fact]
    public void 配布する索引のSQLiteは既知の問題を直した版である()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        Assert.True(new Version(db.ServerVersion) >= new Version(3, 50, 2), db.ServerVersion);
    }

    [Fact]
    public void Avalonia用の試験領域でなければ開かない()
    {
        using var area = new TestArea();
        Directory.CreateDirectory(Path.Combine(area.Root, "tauri", "workspace"));
        Assert.Throws<RecordException>(
            () => Workspace.Open(Path.Combine(area.Root, "tauri", "workspace")));
        Assert.Throws<RecordException>(() => Workspace.Open(@"\\apeiron-test.invalid\share"));
        File.Delete(Path.Combine(area.Root, ".apeiron-test-area.json"));
        Assert.Throws<RecordException>(area.Open);
    }

    [Theory]
    [InlineData("notes")]
    [InlineData(".apeiron")]
    public void リンクになったフォルダの先には書かない(string folder)
    {
        using var area = new TestArea();
        var workspace = area.Open();
        var session = new EditSession(workspace, Note("sample.md")) { Text = "変更" };
        var outside = Path.Combine(area.Root, "outside");
        if (Directory.Exists(area.PathOf(folder))) Directory.Move(area.PathOf(folder), outside);
        else Directory.CreateDirectory(outside);
        var before = Directory.EnumerateFiles(outside).Select(File.ReadAllText).ToArray();
        TestArea.LinkFolder(area.PathOf(folder), outside);
        if (folder == "notes") Assert.Equal(SaveStatus.Failed, session.Save().Status);
        else Assert.Throws<RecordException>(
            () => new RecordIndex(workspace).Rebuild(workspace.Scan()));
        Assert.Equal(before, Directory.EnumerateFiles(outside).Select(File.ReadAllText));
        Assert.Empty(Directory.EnumerateDirectories(outside));
    }
}
