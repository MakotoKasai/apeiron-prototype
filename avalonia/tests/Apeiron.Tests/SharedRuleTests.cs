using System.Text.Json;
using Apeiron.App;
using Apeiron.Core;

namespace Apeiron.Tests;

/// <summary>両候補共通の判定表（shared/test-data/samples）をそのまま使う試験。</summary>
public class SharedRuleTests
{
    private static JsonElement Sample(string name) => JsonDocument.Parse(File.ReadAllBytes(
        Path.Combine(TestArea.Repository, "shared", "test-data", "samples", name))).RootElement;

    private static string[] Strings(JsonElement list) =>
        list.EnumerateArray().Select(e => e.GetString()!).ToArray();

    [Fact]
    public void 競合ファイルの名前を判定例どおりに見分ける()
    {
        var cases = Sample("conflict-cases.json").GetProperty("detect").EnumerateArray().ToList();
        Assert.NotEmpty(cases);
        foreach (var item in cases)
        {
            var name = item.GetProperty("name").GetString()!;
            var names = Strings(item.GetProperty("names")).Append(name).ToHashSet();
            Assert.Equal((name, item.GetProperty("original").GetString()),
                (name, ConflictNames.OriginalOf(name, names)));
        }
    }

    [Fact]
    public void 競合ファイルの次の番号を判定例どおりに選ぶ()
    {
        foreach (var item in Sample("conflict-cases.json").GetProperty("next").EnumerateArray())
            Assert.Equal(item.GetProperty("next").GetString(), ConflictNames.Next(
                item.GetProperty("original").GetString()!, Strings(item.GetProperty("names"))));
    }

    [Fact]
    public void 画像の参照を判定表どおりに扱い_拒否する参照では読む処理を呼ばない()
    {
        using var area = new TestArea();
        foreach (var item in Sample("preview-refs.json").GetProperty("cases").EnumerateArray())
        {
            var reference = item.GetProperty("ref").GetString()!;
            var calls = new List<string>();
            var images = new PreviewImages(area.WorkspaceFolder, path =>
            {
                calls.Add(path);
                return [1];
            });
            var (data, refusal) = images.Load("notes", reference);
            var allowed = item.GetProperty("allow").GetBoolean();
            Assert.Equal((reference, allowed, allowed ? 1 : 0),
                (reference, data is not null, calls.Count));
            Assert.Equal(allowed, refusal is null);
        }
    }

    [Fact]
    public void previewsの外へ出るリンクの画像は読まず_中のリンクは読む()
    {
        using var area = new TestArea();
        var outside = Path.Combine(area.Root, "outside");
        Directory.CreateDirectory(outside);
        File.Copy(area.PathOf("previews/sample.jpg"), Path.Combine(outside, "sample.jpg"));
        Directory.CreateDirectory(area.PathOf("previews/real"));
        File.Copy(area.PathOf("previews/sample.jpg"), area.PathOf("previews/real/sample.jpg"));
        TestArea.LinkFolder(area.PathOf("previews/out"), outside);
        TestArea.LinkFolder(area.PathOf("previews/in"), area.PathOf("previews/real"));

        var images = area.Open().Previews;
        Assert.Null(images.Load("notes", "../previews/out/sample.jpg").Data);
        Assert.NotNull(images.Load("notes", "../previews/in/sample.jpg").Data);
    }

    [Fact]
    public void previewsそのものがリンクなら読まない()
    {
        using var area = new TestArea();
        Directory.Move(area.PathOf("previews"), Path.Combine(area.Root, "moved"));
        TestArea.LinkFolder(area.PathOf("previews"), Path.Combine(area.Root, "moved"));
        Assert.Null(area.Open().Previews.Load("notes", "../previews/sample.jpg").Data);
    }

    [Fact]
    public void 写真を共通の並び順で並べる()
    {
        string[] names = ["b.jpg", "A2.jpg", "a10.jpg", "a_.jpg", "B.jpg", "aB.jpg", "写真.jpg"];
        Array.Sort(names, Workspace.ComparePhotoNames);
        Assert.Equal(["a10.jpg", "A2.jpg", "aB.jpg", "a_.jpg", "B.jpg", "b.jpg", "写真.jpg"], names);
    }

    [Theory]
    [InlineData("暗い部分", 0, 2, "", "暗い部分", 0, "暗い")]
    [InlineData("一\n暗い部分\n三", 4, 2, "", "暗い部分", 2, "暗い")]  // 右から選んだ場合
    [InlineData("一\n暗い部分", 6, 6, "部分", "暗い部分", 2, "部分")]  // 確定した直後
    public void 再変換する範囲を1行の中から選ぶ(string text, int start, int end, string last,
        string line, int lineStart, string target)
    {
        var found = ImeReconversion.Find(text, start, end, last)!.Value;
        Assert.Equal((line, lineStart, target),
            (found.Line, found.LineStart, found.Line.Substring(found.Start, found.Length)));
    }

    [Theory]
    [InlineData("暗い部分", 2, 2, "")]      // 選択がなく、確定もしていない
    [InlineData("暗い部分", 2, 2, "部分")]  // 確定した後にカーソルを動かした
    [InlineData("一\n二", 0, 3, "")]        // 行をまたぐ
    public void 範囲が決まらなければ再変換しない(string text, int start, int end, string last) =>
        Assert.Null(ImeReconversion.Find(text, start, end, last));
}
