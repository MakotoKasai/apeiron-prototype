using System.Diagnostics;
using System.Text.Json;
using Apeiron.App;
using Apeiron.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Apeiron.Tests;

/// <summary>知的生産環境 K01〜K03。手順と期待値は共通の shared/scenarios/knowledge-work.md。</summary>
public class KnowledgeWorkTests
{
    private sealed class Screen : IDisposable
    {
        public TestArea Area { get; } = TestArea.ForK();
        public MainWindow Window { get; } = new();

        public Screen(string note)
        {
            Window.OpenWorkspace(Area.WorkspaceFolder);
            _ = Window.ShowScreenAsync(photos: false);
            Window.Show();
            Settle();
            Select(note);
        }

        public T Find<T>(string name) where T : Control => Window.FindControl<T>(name)!;
        public TextBox Editor => Find<TextBox>("Editor");
        public TextPresenter Presenter => Editor.GetVisualDescendants().OfType<TextPresenter>().Single();
        public StackPanel Preview => Find<StackPanel>("Preview");
        public bool ShowsLinks => Find<Border>("LinkPanel").IsVisible;
        public string[] Links => ShowsLinks
            ? Find<ListBox>("LinkChoices").ItemsSource!.Cast<string>().ToArray() : [];

        public void Select(string note)
        {
            var list = Find<ListBox>("Entries");
            list.SelectedItem = list.ItemsSource!.Cast<Entry>().Single(e => e.Detail == note);
            Settle();
        }

        public void PlaceCaretAfter(string text)
        {
            Editor.Focus();
            Editor.CaretIndex = Editor.Text!.IndexOf(text, StringComparison.Ordinal) + text.Length;
            Settle();
        }

        public void Type(string text)
        {
            foreach (var c in text)
            {
                if (c == '\n') Press(PhysicalKey.Enter);
                else Window.KeyTextInput(c.ToString());
                Settle();
            }
        }

        public void Press(PhysicalKey key)
        {
            Window.KeyPressQwerty(key, RawInputModifiers.None);
            Window.KeyReleaseQwerty(key, RawInputModifiers.None);
            Settle();
        }

        public void Undo(string expected)
        {
            for (var i = 0; i < 100 && Editor.Text != expected; i++) Editor.Undo();
            Assert.Equal(expected, Editor.Text);
            Settle();
        }

        /// <summary>プレビューが追い付くまで待つ。時間ではなく内容で確かめる。</summary>
        public async Task UntilAsync(Func<bool> ready)
        {
            var limit = Stopwatch.StartNew();
            while (!ready())
            {
                Assert.True(limit.Elapsed.TotalSeconds < 10, "プレビューが追従しない");
                await Task.Delay(10);
                Settle();
            }
        }

        public void SaveAndVerify(string? state)
        {
            Window.Save();
            Settle();
            var (code, output) = Area.Run(state is null
                ? ["k-verify", "--candidate", "avalonia"]
                : ["k-verify", "--candidate", "avalonia", "--state", state]);
            Assert.True(code == 0, output);
        }

        private static void Settle() => Dispatcher.UIThread.RunJobs();

        public void Dispose()
        {
            Window.AllowClose();
            Window.Close();
            Area.Dispose();
        }
    }

    private static JsonElement Sample(string name) => JsonDocument.Parse(File.ReadAllText(
        Path.Combine(TestArea.Repository, "shared/test-data/samples", name))).RootElement;

    private static string TextOf(TextBlock block) =>
        block.Inlines is { Count: > 0 } inlines ? inlines.Text! : block.Text ?? "";

    private static IEnumerable<TextBlock> Texts(Panel panel) => panel.GetVisualDescendants().OfType<TextBlock>();

    private static bool Shows(Panel preview, string element, string text) => element switch
    {
        "h2" => Texts(preview).Any(t => TextOf(t) == text && t.FontSize > 15
                                        && t.Inlines!.OfType<Run>().All(r => r.FontWeight == FontWeight.Bold)),
        "li" => Texts(preview).Any(t => TextOf(t) == text && t.FindAncestorOfType<Grid>() is { } row
                                        && row.Children.OfType<Avalonia.Controls.Shapes.Ellipse>().Any()),
        "strong" => Texts(preview).Any(t => t.Inlines?.OfType<Run>()
            .Any(r => r.Text == text && r.FontWeight == FontWeight.Bold) == true),
        _ => throw new ArgumentException(element),
    };

    [AvaloniaTheory]
    [InlineData("heading")]
    [InlineData("list")]
    [InlineData("strong")]
    public async Task K01_入力と取り消しにプレビューが追従し_ほかの段落と画像は作り直さない(string id)
    {
        using var screen = new Screen("k01-live-preview.md");
        var sample = Sample("k01-markdown.json");
        var input = sample.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("id").GetString() == id);
        var expected = input.GetProperty("preview").EnumerateArray()
            .Select(p => (p.GetProperty("element").GetString()!, p.GetProperty("text").GetString()!)).ToList();
        bool Follows() => expected.All(p => Shows(screen.Preview, p.Item1, p.Item2));

        var original = screen.Editor.Text!;
        // 画像は変わった段落の中にある。読み直さないことは、同じ画像のままであることで確かめる
        Avalonia.Media.IImage ShownImage() =>
            Assert.Single(screen.Preview.GetVisualDescendants().OfType<Image>()).Source!;
        var image = ShownImage();
        var title = screen.Preview.Children[0];
        Assert.False(Follows());
        screen.PlaceCaretAfter(sample.GetProperty("insert_after").GetString()!);
        screen.Type(input.GetProperty("inserted").GetString()!);
        var caret = screen.Editor.CaretIndex;
        await screen.UntilAsync(Follows);
        Assert.Equal(caret, screen.Editor.CaretIndex);
        Assert.Same(title, screen.Preview.Children[0]);
        Assert.Same(image, ShownImage());

        screen.Undo(original);
        await screen.UntilAsync(() => !Follows());
        Assert.Same(image, ShownImage());
        screen.SaveAndVerify(null); // 取り消すと、元とバイト単位で同じ

        screen.PlaceCaretAfter(sample.GetProperty("insert_after").GetString()!);
        screen.Type(input.GetProperty("inserted").GetString()!);
        screen.SaveAndVerify($"k01-{id}");
    }

    [AvaloniaFact]
    public void K01_参照の定義が変われば_それを使う段落も作り直す()
    {
        var images = new PreviewImages("none");
        var panel = new StackPanel();
        NotePreview.Render(panel, "前\n\n![図][a]\n\n後\n\n[a]: ../../x.jpg\n", images, "notes");
        var before = panel.Children.ToList();
        Assert.Equal(3, before.Count);
        NotePreview.Render(panel, "前\n\n![図][a]\n\n後\n\n[a]: ../../y.jpg\n", images, "notes");
        Assert.DoesNotContain(panel.Children[1], before);
        NotePreview.Render(panel, "後\n", images, "notes");
        Assert.Single(panel.Children);
    }

    [AvaloniaFact]
    public void K02_候補を絞り込み_選ぶとリンクが入り_1回で取り消せる()
    {
        using var screen = new Screen("k02-wiki-link.md");
        var sample = Sample("k02-links.json");
        screen.PlaceCaretAfter(sample.GetProperty("insert_after").GetString()!);
        var start = screen.Editor.Text!;
        foreach (var filter in sample.GetProperty("filter").EnumerateArray())
        {
            screen.Type(filter.GetProperty("typed").GetString()!);
            Assert.Equal(filter.GetProperty("candidates").EnumerateArray().Select(c => c.GetString()!), screen.Links);
            screen.Undo(start);
            Assert.False(screen.ShowsLinks);
        }

        screen.Type("[[試験");
        var typed = screen.Editor.Text!;
        screen.Press(PhysicalKey.ArrowDown);
        Assert.Equal(typed, screen.Editor.Text);
        screen.Press(PhysicalKey.Enter);
        Assert.False(screen.ShowsLinks);
        Assert.Equal(typed.Replace("：[[試験", "：[[試験資料_87654321]]"), screen.Editor.Text);
        screen.Editor.Undo();
        Assert.Equal(typed, screen.Editor.Text);
        screen.Editor.Redo();
        screen.SaveAndVerify("k02-select-material");
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void K02_候補は入力位置のすぐ下に出る_変換を確定した直後も(bool composes)
    {
        using var screen = new Screen("k02-wiki-link.md");
        screen.PlaceCaretAfter("参照を追加する行：");
        screen.Type("[[");
        if (composes)
        {
            screen.Presenter.PreeditText = "試験";
            Dispatcher.UIThread.RunJobs();
            screen.Presenter.PreeditText = null;
            screen.Window.KeyTextInput("試験"); // Windows では、変換中の文字が消えた後に届く
            Dispatcher.UIThread.RunJobs();
        }
        else screen.Type("試験");
        var panel = screen.Find<Border>("LinkPanel");
        var caret = screen.Presenter.TextLayout.HitTestTextPosition(screen.Editor.CaretIndex);
        var expected = screen.Presenter.TranslatePoint(caret.BottomLeft, panel.GetVisualParent()!)!.Value;
        Assert.True(panel.IsVisible);
        var at = panel.TranslatePoint(default, panel.GetVisualParent()!)!.Value;
        Assert.InRange(at.Y - expected.Y, 0, 8);
        // 右に入りきらなければ、左へ寄せる
        var right = ((Visual)panel.GetVisualParent()!).Bounds.Width - panel.Bounds.Width;
        Assert.InRange(at.X, Math.Min(expected.X, right) - 2, Math.Min(expected.X, right) + 2);
    }

    [AvaloniaFact]
    public void K01_強調は画面でも太く描かれる()
    {
        int Ink(string source)
        {
            var preview = new StackPanel { Width = 400, Background = Brushes.White };
            var window = new MainWindow { Content = preview, Width = 420, Height = 120 };
            NotePreview.Render(preview, source, new PreviewImages(Path.GetTempPath()), Path.GetTempPath());
            window.Show();
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame()!;
            using var pixels = frame.Lock();
            var ink = 0;
            for (var y = 0; y < pixels.Size.Height; y++)
            for (var x = 0; x < pixels.Size.Width; x++)
                ink += 255 - System.Runtime.InteropServices.Marshal.ReadByte(
                    pixels.Address, y * pixels.RowBytes + x * 4 + 1);
            window.AllowClose();
            window.Close();
            return ink;
        }
        var (normal, strong) = (Ink("窓側の光だけを残した。"), Ink("**窓側の光だけ**を残した。"));
        foreach (var weight in new[] { FontWeight.Normal, FontWeight.Bold })
        {
            var typeface = new Typeface(new MainWindow().FontFamily, FontStyle.Normal, weight);
            Assert.True(FontManager.Current.TryGetGlyphTypeface(typeface, out var face));
            TestContext.Current.TestOutputHelper?.WriteLine($"{weight}: {face.FamilyName} {face.Weight}");
            // 日本語の書体がない環境では、どちらも同じ代わりの記号になり、比べられない
            Assert.SkipUnless(face.CharacterToGlyphMap.ContainsGlyph('窓') || OperatingSystem.IsWindows(),
                "日本語の書体がありません");
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"普通 {normal}、強調 {strong}");
        Assert.True(strong > normal * 1.1, $"普通 {normal}、強調 {strong}");
    }

    [AvaloniaFact]
    public void K02_Escで閉じると入力が残り_続けて打っても出し直さない()
    {
        using var screen = new Screen("k02-wiki-link.md");
        screen.PlaceCaretAfter("参照を追加する行：");
        screen.Type("[[試験");
        Assert.Equal(2, screen.Links.Length);
        screen.Press(PhysicalKey.Escape);
        Assert.False(screen.ShowsLinks);
        screen.SaveAndVerify("k02-cancel");
        screen.Type("ノ");
        Assert.False(screen.ShowsLinks);
    }

    [AvaloniaFact]
    public void K02_変換中は候補を隠し_確定のEnterでは選ばない()
    {
        using var screen = new Screen("k02-wiki-link.md");
        screen.PlaceCaretAfter("参照を追加する行：");
        screen.Type("[[");
        Assert.Equal(2, screen.Links.Length);
        screen.Presenter.PreeditText = "試験";
        Dispatcher.UIThread.RunJobs();
        Assert.False(screen.ShowsLinks);
        // 確定の Enter。IME が消し、文字が届いた後も押したままで、繰り返しが届く
        screen.Presenter.PreeditText = null;
        screen.Window.KeyTextInput("試験");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, screen.Links.Length);
        screen.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, screen.Links.Length);
        screen.SaveAndVerify("k02-ime-commit");
        // 離してから、もう一度押した Enter で選ぶ
        screen.Window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        screen.PlaceCaretAfter("参照を追加する行：[[試");
        screen.Type("験");
        screen.Editor.Undo();
        screen.PlaceCaretAfter("参照を追加する行：[[試験");
        screen.Type("ノ");
        Assert.Equal(["試験ノート_12345678"], screen.Links);
        screen.Press(PhysicalKey.Enter);
        screen.SaveAndVerify("k02-select-note");
    }

    [Theory]
    [InlineData("[[試験", 4, "試験")]
    [InlineData("前[[", 3, "")]
    [InlineData("[[試験\n", 5, null)]      // 次の行
    [InlineData("[[試験]]", 6, null)]      // 閉じた後
    [InlineData("[[試験|名]]", 4, null)]   // 既にあるリンクの途中
    [InlineData("[[試験|名", 6, null)]     // 表示名
    [InlineData("[試験", 3, null)]
    [InlineData("[[試 [[別]]", 3, "試")]
    [InlineData("---\na: [[\n---\n", 9, null)] // 付加情報
    public void K02_候補を出す場所(string text, int caret, string? typed) =>
        Assert.Equal(typed, LinkCompletion.Find(text, caret)?.Typed);

    [AvaloniaFact]
    public async Task K03_写真と欠落と範囲外を分けて示し_参照を残したまま編集できる()
    {
        using var screen = new Screen("k03-images.md");
        Assert.True(File.Exists(Path.Combine(screen.Area.Root, "avalonia", "outside.jpg")));
        Assert.Single(screen.Preview.GetVisualDescendants().OfType<Image>());
        string Near(string label) => Texts(screen.Preview).Select(TextOf).Single(t => t.Contains(label));
        Assert.Contains("見つかりません", Near("欠落した画像"));
        Assert.Contains("外を指すため、読み込みません", Near("範囲外の画像"));
        var shown = Texts(screen.Preview).Select(TextOf).ToList();
        Assert.Contains("窓の光を残した写真。", shown);
        Assert.Contains("三枚を見終えた後の文章。", shown);

        var original = screen.Editor.Text!;
        screen.PlaceCaretAfter("三枚を見終えた後の文章。");
        screen.Type("追記");
        await screen.UntilAsync(() => Texts(screen.Preview).Any(t => TextOf(t).EndsWith("文章。追記")));
        Assert.Equal(original.Replace("後の文章。", "後の文章。追記"), screen.Editor.Text);
        screen.Undo(original);
        screen.SaveAndVerify(null);
    }

    [Fact]
    public void K03_範囲外の画像は_実在しても開かない()
    {
        using var area = TestArea.ForK();
        var reads = new List<string>();
        var images = new PreviewImages(area.WorkspaceFolder, path =>
        {
            reads.Add(Path.GetFileName(path));
            return File.ReadAllBytes(path);
        });
        foreach (var example in Sample("k03-images.json").GetProperty("cases").EnumerateArray())
        {
            var (data, refusal) = images.Load("notes", example.GetProperty("ref").GetString()!);
            Assert.Equal(example.GetProperty("result").GetString(), data is not null ? "show"
                : refusal!.Contains("見つかりません") ? "missing" : refusal.Contains("外を指す") ? "outside" : refusal);
        }
        Assert.DoesNotContain("outside.jpg", reads);
    }
}
