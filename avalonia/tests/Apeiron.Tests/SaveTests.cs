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

    [Theory, MemberData(nameof(Records))]
    public async Task 置き換えた瞬間に強制終了しても_新版と退避した旧版が残る(RecordKind kind, string name)
    {
        var file = new RecordFile(kind, name);
        for (var i = 0; i < KillsPerPoint; i++)
        {
            using var area = new TestArea();
            var before = area.Bytes(file.RelativePath);
            var after = Changed(area, file, $"編集 {i}\n");
            await KillAt(area, file, SavePoint.Swapped, $"編集 {i}\n");
            var workspace = area.Open();
            Assert.Equal(after, workspace.Read(file).Loaded);
            // 退避したものが外部の変更かもしれないので、自動では消さずに知らせる
            var kept = Assert.Single(area.Names(file.Folder), n => n.EndsWith(".tmp"));
            Assert.Equal(before, area.Bytes($"{file.Folder}/{kept}"));
            Assert.Contains(workspace.Scan().Warnings, w => w.Contains(kept));
            Assert.Equal(SaveStatus.Saved, new EditSession(workspace, file) { Text = "次の保存\n" }.Save().Status);
        }
        output.WriteLine($"{kind} Swapped: {KillsPerPoint} 回とも新版。退避した旧版も残る");
    }

    private static async Task KillAt(TestArea area, RecordFile file, SavePoint point, string text)
    {
        using var process = await HoldAt(area, file, point, text);
        await Kill(process);
    }

    /// <summary>別のプロセスで保存を始め、指定した位置で止まるまで待つ。</summary>
    private static async Task<Process> HoldAt(TestArea area, RecordFile file, SavePoint point, string text)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true };
        foreach (var arg in new[] { typeof(Probe.Program).Assembly.Location, "hold",
                     area.WorkspaceFolder, file.Kind.ToString(), file.Name, point.ToString(), text })
            start.ArgumentList.Add(arg);
        var process = Process.Start(start)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Assert.Equal(Probe.Program.Ready, await process.StandardOutput.ReadLineAsync(limit.Token));
        return process;
    }

    private static async Task Kill(Process process)
    {
        process.Kill();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(limit.Token);
    }

    // ---- 保存の重なり（2 つの画面・プロセスが同じファイルを保存する） ----

    [Theory, MemberData(nameof(Records))]
    public async Task 保存が重なっても_保存済みと知らせた編集が消えない(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        using var firstReady = new ManualResetEventSlim();
        using var secondReady = new ManualResetEventSlim(); // 2 つ目が同じ地点に着いたか、終わった
        using var firstDone = new ManualResetEventSlim();
        var limit = TimeSpan.FromSeconds(30);
        var cancel = TestContext.Current.CancellationToken;
        var first = new EditSession(area.Open(), file, at =>
        {
            if (at != SavePoint.TempWritten) return;
            firstReady.Set();
            secondReady.Wait(limit, cancel);
        }) { Text = "first\n" };
        var second = new EditSession(area.Open(), file, at =>
        {
            if (at != SavePoint.TempWritten) return;
            secondReady.Set();
            firstDone.Wait(limit, cancel);
        }) { Text = "second\n" };

        var saving = Task.Run(() => { var r = first.Save(); firstDone.Set(); return r; }, cancel);
        Assert.True(firstReady.Wait(limit, cancel));
        var other = await Task.Run(() => { var r = second.Save(); secondReady.Set(); return r; }, cancel);
        Assert.Equal(SaveStatus.Saved, (await saving).Status);
        Assert.EndsWith("first\n", area.Text(file.RelativePath)); // ここで失われていた

        // 保存できなかった側は、失敗を知らせて編集を続けられる
        Assert.Equal(SaveStatus.Failed, other.Status);
        Assert.Contains("ほかの画面", other.Message);
        Assert.Equal((true, "second\n"), (second.IsDirty, second.Text));
        Assert.Equal(SaveStatus.Conflict, second.Save().Status);
        Assert.EndsWith("first\n", area.Text(file.RelativePath));
        Assert.EndsWith("second\n", area.Text($"{Stem(file)}.conflict-1.md"));
        Assert.DoesNotContain(area.Names(file.Folder), n => n.EndsWith(".tmp"));
    }

    [Theory, MemberData(nameof(Records))]
    public async Task 別のプロセスが保存中なら待って失敗とし_強制終了の後は保存できる(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var session = new EditSession(area.Open(), file) { Text = "こちらの編集\n" };
        using (var process = await HoldAt(area, file, SavePoint.TempWritten, "別のプロセス\n"))
        {
            var temp = area.Bytes(file.RelativePath + ".tmp");
            Assert.Equal(SaveStatus.Failed, session.Save().Status);
            Assert.Equal((true, "こちらの編集\n"), (session.IsDirty, session.Text));
            Assert.Equal(temp, area.Bytes(file.RelativePath + ".tmp")); // 相手の一時ファイルに触れない
            await Kill(process);
        }
        Assert.Equal(SaveStatus.Saved, session.Save().Status);
        Assert.EndsWith("こちらの編集\n", area.Text(file.RelativePath));
        Assert.DoesNotContain(area.Names(file.Folder), n => n.EndsWith(".tmp"));
    }

    // ---- 一致を確かめた後、置き換えるまでの間の外部変更 ----

    private static void WriteInPlace(string path, byte[] content) => File.WriteAllBytes(path, content);
    private static void WriteByRename(string path, byte[] content)
    {
        File.WriteAllBytes(path + ".editor", content);
        File.Move(path + ".editor", path, overwrite: true);
    }

    public static TheoryData<RecordKind, string, bool> RecordsAndEditors => new()
    {
        { RecordKind.Memo, TestArea.MemoB, false }, { RecordKind.Memo, TestArea.MemoB, true },
        { RecordKind.Note, "sample.md", false }, { RecordKind.Note, "sample.md", true },
    };

    [Theory, MemberData(nameof(RecordsAndEditors))]
    public void 一致を確かめた後の外部変更も残す(RecordKind kind, string name, bool byRename)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var external = (byte[])[.. area.Bytes(file.RelativePath), .. "external\n"u8];
        var expected = Changed(area, file, "third\n");
        var session = new EditSession(area.Open(), file, at =>
        {
            if (at != SavePoint.BeforeReplace) return;
            if (byRename) WriteByRename(area.PathOf(file.RelativePath), external);
            else WriteInPlace(area.PathOf(file.RelativePath), external);
        }) { Text = "third\n" };
        var result = session.Save();
        Assert.Equal(SaveStatus.Conflict, result.Status);
        Assert.Contains($"{Stem(file)}.conflict-1.md", result.Message);
        Assert.Equal(external, area.Bytes(file.RelativePath));
        Assert.Equal(expected, area.Bytes($"{Stem(file)}.conflict-1.md"));
        Assert.DoesNotContain(area.Names(file.Folder), n => n.EndsWith(".tmp"));
    }

    [Theory, MemberData(nameof(Records))]
    public void 一致を確かめた後に外部で削除されたら_正本を復活させない(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var session = new EditSession(area.Open(), file, at =>
        {
            if (at == SavePoint.BeforeReplace) File.Delete(area.PathOf(file.RelativePath));
        }) { Text = "編集\n" };
        Assert.Equal(SaveStatus.Conflict, session.Save().Status);
        Assert.False(File.Exists(area.PathOf(file.RelativePath)));
        Assert.EndsWith("編集\n", area.Text($"{Stem(file)}.conflict-1.md"));
        Assert.DoesNotContain(area.Names(file.Folder), n => n.EndsWith(".tmp"));
    }

    [Theory, MemberData(nameof(Records))]
    public void 置き換えた直後にも外部変更が続いたら_3つとも残す(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var path = area.PathOf(file.RelativePath);
        var loaded = area.Bytes(file.RelativePath);
        byte[] one = [.. loaded, .. "外部 1\n"u8], two = [.. loaded, .. "外部 2\n"u8];
        var mine = Changed(area, file, "編集\n");
        var session = new EditSession(area.Open(), file, at =>
        {
            if (at == SavePoint.BeforeReplace) File.WriteAllBytes(path, one);
            if (at == SavePoint.Swapped) File.WriteAllBytes(path, two);
        }) { Text = "編集\n" };
        Assert.Equal(SaveStatus.Conflict, session.Save().Status);
        Assert.Equal(two, File.ReadAllBytes(path)); // 最後に書かれたもの
        Assert.Equal(one, area.Bytes($"{Stem(file)}.conflict-1.md"));
        Assert.Equal(mine, area.Bytes($"{Stem(file)}.conflict-2.md"));
        Assert.DoesNotContain(area.Names(file.Folder), n => n.EndsWith(".tmp"));
    }

    [Theory, MemberData(nameof(Records))]
    public void Windowsで外部のアプリが書き込み中なら_後から書いた内容も残る(RecordKind kind, string name)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows の共有の排他を使う試験");
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var path = area.PathOf(file.RelativePath);
        var external = (byte[])[.. area.Bytes(file.RelativePath), .. "遅れて書いた\n"u8];
        FileStream Writer() => new(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

        // 保存の前から書き込み中なら、置き換えずに失敗を知らせる
        var session = new EditSession(area.Open(), file) { Text = "編集\n" };
        using (Writer())
            Assert.Equal(SaveStatus.Failed, session.Save().Status);
        Assert.Equal((true, "編集\n"), (session.IsDirty, session.Text));

        // 一致を確かめた後に書き込みを始めたら、退避した実物を元へ戻して競合にする
        FileStream? writer = null;
        session = new EditSession(area.Open(), file, at =>
        {
            if (at == SavePoint.BeforeReplace) writer ??= Writer();
        }) { Text = "編集\n" };
        var status = session.Save().Status;
        using (writer) writer!.Write(external);
        Assert.True(status == SaveStatus.Conflict, $"{status} {string.Join(" ", area.Names(file.Folder))}");
        Assert.Equal(external, File.ReadAllBytes(path));
        Assert.EndsWith("編集\n", area.Text($"{Stem(file)}.conflict-1.md"));
        Assert.DoesNotContain(area.Names(file.Folder), n => n.EndsWith(".tmp"));
    }

    /// <summary>
    /// OS の置き換えは「正本を退避」「一時ファイルを正本に」の順。その間で止まった状態を、実際の保存で
    /// 残ったファイルから作る。退避した旧版の名前を返す。
    /// </summary>
    private static string InterruptReplace(TestArea area, RecordFile file, string text)
    {
        var path = area.PathOf(file.RelativePath);
        var before = area.Names(file.Folder);
        var session = new EditSession(area.Open(), file, at =>
        {
            if (at == SavePoint.Swapped) throw new IOException("stopped");
        }) { Text = text };
        Assert.Equal(SaveStatus.Failed, session.Save().Status);
        File.Move(path, path + ".tmp");
        return Assert.Single(area.Names(file.Folder).Except(before), n => n != file.Name + ".tmp");
    }

    private static void AssertNotRecovered(TestArea area, RecordFile file)
    {
        var before = area.Names(file.Folder).ToDictionary(n => n, n => area.Text($"{file.Folder}/{n}"));
        for (var restart = 0; restart < 3; restart++) // 再起動を繰り返しても同じ
        {
            var workspace = area.Open();
            var contents = workspace.Scan();
            Assert.False(File.Exists(area.PathOf(file.RelativePath)));
            Assert.DoesNotContain(contents.Warnings, w => w.Contains("元に戻しました"));
            Assert.Contains(contents.Warnings, w => w.Contains("自動では戻していません") && w.Contains(file.RelativePath));
            Assert.Equal(3, contents.Memos.Count + contents.Notes.Count); // 消えた 1 件だけが減る
            var index = new RecordIndex(workspace);
            index.Rebuild(contents);
            Assert.Equal(file.Kind == RecordKind.Memo ? 0 : 1, index.MemosOf("b0000000-0000-4000-8000-00000000000b").Count);
            Assert.Equal(before, area.Names(file.Folder).ToDictionary(n => n, n => area.Text($"{file.Folder}/{n}")));
        }
        var (code, text) = area.Run("clean", "--yes");
        Assert.True(code == 2, text); // 共通の片付けも消さずに止まる
    }

    [Theory, MemberData(nameof(Records))]
    public void 置き換えの途中で止まり正本の名前が消えていたら_開くときに旧版を戻す(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var old = area.Bytes(file.RelativePath);
        InterruptReplace(area, file, "新版\n");

        var contents = area.Open().Scan();
        Assert.Equal(old, area.Bytes(file.RelativePath));
        Assert.Contains(contents.Warnings, w => w.Contains("元に戻しました") && w.Contains(file.RelativePath));
        Assert.Equal((2, 2), (contents.Memos.Count, contents.Notes.Count));
    }

    [Theory, MemberData(nameof(Records))]
    public async Task 別々の保存で残った書きかけの競合ファイルを_旧版として戻さない(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var path = area.PathOf(file.RelativePath);
        var session = new EditSession(area.Open(), file, at =>
        {
            if (at == SavePoint.WritingConflict) throw new IOException("stopped");
        }) { Text = "abcdefgh\n" };
        File.AppendAllText(path, "new external\n");
        Assert.Equal(SaveStatus.Failed, session.Save().Status); // 競合ファイルが書きかけで残る
        await KillAt(area, file, SavePoint.WritingTemp, "別の保存\n");
        File.Delete(path);
        // Windows では終了した直後もファイルが一瞬閉じ切らないので、比べるために読めるまで待つ
        Assert.True(SpinWait.SpinUntil(() =>
        {
            try { return area.Bytes(file.RelativePath + ".tmp").Length > 0; }
            catch (IOException) { return false; }
        }, TimeSpan.FromSeconds(10)));
        AssertNotRecovered(area, file);
    }

    [Theory, MemberData(nameof(Records))]
    public void 退避した旧版か一時ファイルが保存したときと違えば_戻さずに知らせる(RecordKind kind, string name)
    {
        var file = new RecordFile(kind, name);
        foreach (var change in new Action<string, string>[]
                 {
                     (kept, _) => File.AppendAllText(kept, "x"),
                     (_, temp) => File.AppendAllText(temp, "x"),
                     // 中身が同じでも、別の保存で書かれた一時ファイル
                     (_, temp) => File.SetLastWriteTimeUtc(temp, File.GetLastWriteTimeUtc(temp).AddSeconds(2)),
                 })
        {
            using var area = new TestArea();
            var kept = InterruptReplace(area, file, "新版\n");
            change(area.PathOf($"{file.Folder}/{kept}"), area.PathOf(file.RelativePath + ".tmp"));
            AssertNotRecovered(area, file);
        }
    }

    [Theory, MemberData(nameof(Records))]
    public void 退避の候補が複数あれば_確かめられた旧版だけを戻し_なければ戻さない(RecordKind kind, string name)
    {
        var file = new RecordFile(kind, name);
        foreach (var hasValid in new[] { true, false })
        {
            using var area = new TestArea();
            var old = area.Bytes(file.RelativePath);
            var partial = new[] { 1, 2 }.Select(n => $"{Stem(file)}.conflict-{n}.md.tmp").ToList();
            foreach (var path in partial) File.WriteAllText(area.PathOf(path), "書きかけ");
            var kept = area.PathOf($"{file.Folder}/{InterruptReplace(area, file, "新版\n")}");
            if (!hasValid)
            {
                File.WriteAllBytes(kept, old[..^3]); // 旧版も途中までしかない
                AssertNotRecovered(area, file);
                continue;
            }
            Assert.Contains(area.Open().Scan().Warnings, w => w.Contains("元に戻しました"));
            Assert.Equal(old, area.Bytes(file.RelativePath));
            area.Open();
            Assert.Equal(old, area.Bytes(file.RelativePath));
            Assert.All(partial, path => Assert.Equal("書きかけ", area.Text(path)));
        }
    }

    [Theory, MemberData(nameof(Records))]
    public void 外部で削除されただけなら_退避した旧版が残っていても戻さない(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        InterruptReplace(area, file, "新版\n");
        File.Delete(area.PathOf(file.RelativePath + ".tmp")); // 置き換えは終わり、その後で正本が消された
        Assert.DoesNotContain(area.Open().Scan().Warnings, w => w.Contains("元に戻しました"));
        Assert.False(File.Exists(area.PathOf(file.RelativePath)));
    }

    [Theory, MemberData(nameof(Records))]
    public void 元のファイルが削除された後も_開き直して競合ファイルを通常の記録に混ぜない(RecordKind kind, string name)
    {
        using var area = new TestArea();
        var file = new RecordFile(kind, name);
        var session = new EditSession(area.Open(), file) { Text = "退避した編集\n" };
        var expected = Changed(area, file, "退避した編集\n");
        File.Delete(area.PathOf(file.RelativePath));
        Assert.Equal(SaveStatus.Conflict, session.Save().Status);

        // 由来の分からない似た名前は、通常の記録のまま
        File.Copy(area.PathOf($"{Stem(file)}.conflict-1.md"), area.PathOf($"{file.Folder}/unknown.conflict-1.md"));
        var workspace = area.Open(); // 再起動
        var contents = workspace.Scan();
        var conflict = $"{Stem(file)}.conflict-1.md";
        Assert.Contains(contents.Warnings, w => w.Contains(conflict));
        var names = contents.Memos.Select(m => m.File).Concat(contents.Notes).Select(f => f.RelativePath).ToList();
        Assert.DoesNotContain(conflict, names);
        Assert.Contains($"{file.Folder}/unknown.conflict-1.md", names);
        Assert.Equal((2, 2), (contents.Memos.Count, contents.Notes.Count)); // 1 件減り、似た名前が 1 件増えた

        var index = new RecordIndex(workspace);
        index.Rebuild(contents);
        Assert.DoesNotContain(conflict, index.MemosOf("b0000000-0000-4000-8000-00000000000b").Select(f => f.RelativePath));
        Assert.Equal(expected, area.Bytes(conflict));
    }

    [Fact]
    public void 既知の元ファイル名は共通ツールと同じ()
    {
        var text = File.ReadAllText(Path.Combine(TestArea.Repository, "shared", "test-data", "area.py"));
        var expected = System.Text.RegularExpressions.Regex.Matches(text, "\"workspace/((?:memos|notes)/[^\"]+)\"")
            .Select(m => m.Groups[1].Value).Distinct().Order();
        Assert.Equal(expected, Workspace.KnownRecords.Order());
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
    public void Windowsの窓でIMEからの問い合わせと変換の知らせを処理できる()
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
