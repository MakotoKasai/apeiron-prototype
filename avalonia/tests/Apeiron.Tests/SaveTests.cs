using System.Diagnostics;
using System.Text;
using Apeiron.Core;

namespace Apeiron.Tests;

/// <summary>G01（保存の中断と競合）。撮影メモとノートの両方で行う。</summary>
public class SaveTests(ITestOutputHelper output)
{
    private const int KillsPerPoint = 20;

    public static TheoryData<RecordKind, string> Records => new()
    {
        { RecordKind.Memo, TestArea.MemoB },
        { RecordKind.Note, "sample.md" },
    };

    private static string Stem(RecordFile file) => file.RelativePath[..^3];

    private static byte[] Changed(TestArea area, RecordFile file, string text) =>
        RecordDocument.Parse(file.Kind, area.Bytes(file.RelativePath)).Build(text);

    // ---- 保存の中断 ----

    [Theory]
    [InlineData(RecordKind.Memo, TestArea.MemoB, SavePoint.WritingTemp, false)]
    [InlineData(RecordKind.Memo, TestArea.MemoB, SavePoint.BeforeReplace, false)]
    [InlineData(RecordKind.Memo, TestArea.MemoB, SavePoint.Replaced, true)]
    [InlineData(RecordKind.Note, "sample.md", SavePoint.WritingTemp, false)]
    [InlineData(RecordKind.Note, "sample.md", SavePoint.BeforeReplace, false)]
    [InlineData(RecordKind.Note, "sample.md", SavePoint.Replaced, true)]
    public async Task 強制終了しても完全な旧版か新版が残る(RecordKind kind, string name,
        SavePoint point, bool expectNew)
    {
        var file = new RecordFile(kind, name);
        int old = 0, updated = 0;
        for (var i = 0; i < KillsPerPoint; i++)
        {
            using var area = new TestArea();
            var text = $"強制終了の試験 {i}\n" + string.Concat(Enumerable.Repeat("窓の光と影。\n", 2000));
            var before = area.Bytes(file.RelativePath);
            var after = Changed(area, file, text);
            await KillAt(area, file, point, text);

            // 「再起動」して、読めることと、どちらの版かを確かめる
            var workspace = area.Open();
            var reopened = workspace.Read(file).Loaded;
            if (reopened.AsSpan().SequenceEqual(before)) old++;
            else if (reopened.AsSpan().SequenceEqual(after)) updated++;
            else Assert.Fail($"{i + 1} 回目：旧版でも新版でもない（{reopened.Length} バイト）");
            Assert.Equal(!expectNew, workspace.Scan().Warnings.Any(w => w.Contains("一時ファイル")));

            // 一時ファイルが残っていても、次の保存ができる
            var session = new EditSession(workspace, file) { Text = "次の保存\n" };
            Assert.Equal(SaveStatus.Saved, session.Save().Status);
            Assert.DoesNotContain(area.Names(file.Folder), n => n.EndsWith(".tmp"));
        }
        output.WriteLine($"{kind} {point}: {KillsPerPoint} 回中 旧版 {old}、新版 {updated}、不完全 0");
        Assert.Equal(expectNew ? (0, KillsPerPoint) : (KillsPerPoint, 0), (old, updated));
    }

    private static async Task KillAt(TestArea area, RecordFile file, SavePoint point, string text)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true };
        foreach (var arg in new[] { typeof(Probe.Program).Assembly.Location, "hold",
                     area.WorkspaceFolder, file.Kind.ToString(), file.Name, point.ToString(), text })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Assert.Equal(Probe.Program.Ready, await process.StandardOutput.ReadLineAsync(limit.Token));
        process.Kill();
        await process.WaitForExitAsync(limit.Token);
    }

    // ---- 保存の競合 ----

    [Theory, MemberData(nameof(Records))]
    public void 競合すると外部の変更と編集中の全文が両方残り_再起動後も保たれる(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var expected = Changed(area, file, "アプリでの編集\n");
        var session = new EditSession(area.Open(), file) { Text = "アプリでの編集\n" };
        var external = (byte[])[.. area.Bytes(file.RelativePath), .. "外部の追記\n"u8];
        File.WriteAllBytes(area.PathOf(file.RelativePath), external);

        var result = session.Save();
        Assert.Equal(SaveStatus.Conflict, result.Status);
        Assert.Contains($"{Stem(file)}.conflict-1.md", result.Message);
        Assert.Equal(external, area.Bytes(file.RelativePath));
        Assert.Equal(expected, area.Bytes($"{Stem(file)}.conflict-1.md"));
        Assert.DoesNotContain(area.Names(file.Folder), n => n.EndsWith(".tmp"));

        var contents = area.Open().Scan(); // 再起動
        Assert.Contains(contents.Warnings, w => w.Contains($"{Stem(file)}.conflict-1.md"));
        Assert.Equal((2, 2), (contents.Memos.Count, contents.Notes.Count));
        var (code, text) = area.Run("clean", "--yes");
        Assert.True(code == 2, text); // 共通の片付けが拒否する
        Assert.Equal(expected, area.Bytes($"{Stem(file)}.conflict-1.md"));
    }

    [Theory, MemberData(nameof(Records))]
    public void 置き換える直前の外部変更も見つける(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var external = (byte[])[.. area.Bytes(file.RelativePath), .. "直前の追記\n"u8];
        var session = new EditSession(area.Open(), file, at =>
        {
            if (at == SavePoint.TempWritten) File.WriteAllBytes(area.PathOf(file.RelativePath), external);
        }) { Text = "編集\n" };
        Assert.Equal(SaveStatus.Conflict, session.Save().Status);
        Assert.Equal(external, area.Bytes(file.RelativePath));
    }

    [Theory, MemberData(nameof(Records))]
    public void 使われている番号と残った一時ファイルを避け_欠番を使う(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        void Put(string suffix) => File.WriteAllText(area.PathOf(Stem(file) + suffix), suffix);
        Put(".conflict-1.md");
        Put(".conflict-2.md.tmp"); // 前の保存の途中で残ったもの
        Put(".conflict-4.md");
        foreach (var expected in new[] { 3, 5 })
        {
            var session = new EditSession(area.Open(), file) { Text = $"編集 {expected}\n" };
            File.AppendAllText(area.PathOf(file.RelativePath), "外部\n");
            Assert.EndsWith($".conflict-{expected}.md", session.Save().ConflictName);
            Assert.EndsWith($"編集 {expected}\n", area.Text($"{Stem(file)}.conflict-{expected}.md"));
        }
        foreach (var suffix in new[] { ".conflict-1.md", ".conflict-2.md.tmp", ".conflict-4.md" })
            Assert.Equal(suffix, area.Text(Stem(file) + suffix));
    }

    [Theory, MemberData(nameof(Records))]
    public void 確定する時点で番号が使われたら次の番号にする(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var session = new EditSession(area.Open(), file, at =>
        {
            if (at == SavePoint.ConflictWritten)
                File.WriteAllText(area.PathOf($"{Stem(file)}.conflict-1.md"), "割り込み");
        }) { Text = "編集\n" };
        File.AppendAllText(area.PathOf(file.RelativePath), "外部\n");
        Assert.EndsWith(".conflict-2.md", session.Save().ConflictName);
        Assert.Equal("割り込み", area.Text($"{Stem(file)}.conflict-1.md"));
        Assert.EndsWith("編集\n", area.Text($"{Stem(file)}.conflict-2.md"));
        Assert.DoesNotContain(area.Names(file.Folder), n => n.EndsWith(".tmp"));
    }

    [Theory, MemberData(nameof(Records))]
    public void 競合ファイルを書けなければ失敗とし_編集を続けて保存し直せる(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var fail = true;
        var session = new EditSession(area.Open(), file, at =>
        {
            if (fail && at == SavePoint.WritingConflict) throw new IOException("disk full");
        }) { Text = "編集\n" };
        File.AppendAllText(area.PathOf(file.RelativePath), "外部\n");
        var external = area.Bytes(file.RelativePath);

        Assert.Equal(SaveStatus.Failed, session.Save().Status);
        Assert.True(session.IsDirty);
        Assert.Equal("編集\n", session.Text);
        Assert.Equal(external, area.Bytes(file.RelativePath));
        Assert.DoesNotContain(area.Names(file.Folder), n => n.EndsWith(".conflict-1.md"));

        fail = false;
        session.Text = "編集の続き\n";
        var name2 = session.Save().ConflictName!;
        Assert.EndsWith("編集の続き\n", area.Text($"{file.Folder}/{name2}"));
    }

    [Theory, MemberData(nameof(Records))]
    public void 開いた後に外部で削除されても編集内容が残る(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var session = new EditSession(area.Open(), file) { Text = "編集\n" };
        File.Delete(area.PathOf(file.RelativePath));
        Assert.Equal(SaveStatus.Conflict, session.Save().Status);
        Assert.False(File.Exists(area.PathOf(file.RelativePath)));
        Assert.EndsWith("編集\n", area.Text($"{Stem(file)}.conflict-1.md"));
    }

    [Theory, MemberData(nameof(Records))]
    public void 通常の保存に失敗したら旧版と編集内容が残る(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var before = area.Bytes(file.RelativePath);
        var fail = true;
        var session = new EditSession(area.Open(), file, at =>
        {
            if (fail && at == SavePoint.WritingTemp) throw new IOException("disk full");
        }) { Text = "編集\n" };
        Assert.Equal(SaveStatus.Failed, session.Save().Status);
        Assert.Equal(before, area.Bytes(file.RelativePath));
        Assert.True(session.IsDirty);
        Assert.DoesNotContain(area.Names(file.Folder), n => n.EndsWith(".tmp"));
        fail = false;
        Assert.Equal(SaveStatus.Saved, session.Save().Status);
    }

    [Theory, MemberData(nameof(Records))]
    public void Windowsで書き込めないファイルは失敗として扱う(RecordKind kind, string name)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows の読み取り専用属性と共有の排他を使う試験");
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var path = area.PathOf(file.RelativePath);
        var before = File.ReadAllBytes(path);
        var session = new EditSession(area.Open(), file) { Text = "編集\n" };
        File.SetAttributes(path, FileAttributes.ReadOnly);
        Assert.Equal(SaveStatus.Failed, session.Save().Status);
        File.SetAttributes(path, FileAttributes.Normal);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(SaveStatus.Failed, session.Save().Status);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(SaveStatus.Saved, session.Save().Status);
    }

    [Fact]
    public void Windowsの窓でIMEからの再変換の問い合わせに答える()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows の窓が必要な試験");
        using var area = new TestArea();
        var start = new ProcessStartInfo("dotnet")
            { RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var arg in new[] { typeof(Probe.Program).Assembly.Location, "reconvert",
                     area.WorkspaceFolder })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, text);
    }
}
