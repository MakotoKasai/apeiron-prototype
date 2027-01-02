using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Apeiron.App;
using Apeiron.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;

namespace Apeiron.Tests;

/// <summary>
/// 編集欄の中での表示の試作。見出し、強調、画像 1 枚まで。例は K01・K03 と同じものを使う。
/// 画面のない環境の試験なので、実機の日本語入力は確かめていない。
/// </summary>
public class InlineDisplayTests
{
    private sealed class Screen : IDisposable
    {
        public TestArea Area { get; } = TestArea.ForK();
        public MainWindow Window { get; } = new();

        public Screen(string note, string? content = null, (string Note, string Content)? other = null)
        {
            if (other is var (name, text)) File.WriteAllText(PathOf(name), text);
            if (content is not null) File.WriteAllText(PathOf(note), content);
            Window.OpenWorkspace(Area.WorkspaceFolder);
            _ = Window.ShowScreenAsync(photos: false);
            Window.Show();
            Settle();
            Select(note);
            Toggle(true);
        }

        public string PathOf(string note) => Path.Combine(Area.WorkspaceFolder, "notes", note);
        public TextEditor Editor => Window.FindControl<TextEditor>("InlineEditor")!;
        public TextBox Plain => Window.FindControl<TextBox>("Editor")!;
        public TextView View => Editor.TextArea.TextView;
        public Image[] Images => View.GetVisualDescendants().OfType<Image>().ToArray();

        public void Select(string note)
        {
            var list = Window.FindControl<ListBox>("Entries")!;
            list.SelectedItem = list.ItemsSource!.Cast<Entry>().Single(e => e.Detail == note);
            Settle();
        }

        public void Toggle(bool on)
        {
            Window.FindControl<CheckBox>("InlineToggle")!.IsChecked = on;
            Settle();
        }

        public void PlaceCaretAfter(string text)
        {
            Editor.TextArea.Focus();
            Editor.CaretOffset = Editor.Text.IndexOf(text, StringComparison.Ordinal) + text.Length;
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

        public void Press(PhysicalKey key, RawInputModifiers with = RawInputModifiers.None)
        {
            Window.KeyPressQwerty(key, with);
            Window.KeyReleaseQwerty(key, with);
            Settle();
        }

        /// <summary>画面に出ている、その文字の大きさと太さ。</summary>
        public (double Size, FontWeight Weight) StyleOf(string text)
        {
            var offset = Editor.Text.IndexOf(text, StringComparison.Ordinal);
            var line = Editor.Document.GetLineByOffset(offset);
            View.EnsureVisualLines();
            var element = View.GetOrConstructVisualLine(line).Elements
                .Last(e => e.RelativeTextOffset <= offset - line.Offset && e.DocumentLength > 0);
            return (element.TextRunProperties.FontRenderingEmSize, element.TextRunProperties.Typeface.Weight);
        }

        public TextInputMethodClient InputClient
        {
            get
            {
                var request = new TextInputMethodClientRequestedEventArgs
                    { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
                Editor.TextArea.RaiseEvent(request);
                return request.Client!;
            }
        }

        public void SaveAndVerify(string? state)
        {
            Window.Save();
            Settle();
            string[] options = state is null ? [] : ["--state", state];
            var (code, output) = Area.Run(["k-verify", "--candidate", "avalonia", .. options]);
            Assert.True(code == 0, output);
        }

        public static void Settle() => Dispatcher.UIThread.RunJobs();

        public void Dispose()
        {
            Window.AllowClose();
            Window.Close();
            Area.Dispose();
        }
    }

    private const string Before = "光の入る範囲を変えた。";

    private static string Inserted(string id) => JsonDocument.Parse(File.ReadAllText(
            Path.Combine(TestArea.Repository, "shared/test-data/samples/k01-markdown.json"))).RootElement
        .GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("id").GetString() == id)
        .GetProperty("inserted").GetString()!;

    [AvaloniaTheory]
    [InlineData("heading", "窓の光", 22)]
    [InlineData("strong", "窓側の光だけ", 16)]
    public void 見出しと強調を編集欄の中で見せ_取り消しと保存で原文が変わらない(string id, string text, double size)
    {
        using var screen = new Screen("k01-live-preview.md");
        var original = screen.Editor.Text;
        screen.PlaceCaretAfter(Before);
        screen.Type(Inserted(id));
        var caret = screen.Editor.CaretOffset;
        Assert.Equal((size, FontWeight.Bold), screen.StyleOf(text));
        Assert.Equal((16, FontWeight.Normal), screen.StyleOf(Before));
        Assert.Equal(original.IndexOf(Before, StringComparison.Ordinal) + Before.Length + Inserted(id).Length, caret);
        for (var i = 0; i < 100 && screen.Editor.Text != original; i++) screen.Press(PhysicalKey.Z, RawInputModifiers.Control);
        Assert.Equal(original, screen.Editor.Text);
        screen.SaveAndVerify(null);

        screen.PlaceCaretAfter(Before);
        screen.Type(Inserted(id));
        screen.SaveAndVerify($"k01-{id}");
    }

    [AvaloniaFact]
    public void 最初の画像だけを参照の下の行に出し_前後を編集しても読み直さない()
    {
        using var screen = new Screen("k03-images.md");
        var original = screen.Editor.Text;
        var image = Assert.Single(screen.Images);
        var source = image.Source;
        var end = original.IndexOf("](../previews/sample.jpg)", StringComparison.Ordinal) + "](../previews/sample.jpg)".Length;
        screen.Editor.TextArea.Focus();
        screen.Editor.CaretOffset = end;
        Screen.Settle();
        var caret = screen.InputClient.CursorRectangle;
        var top = image.TranslatePoint(default, screen.View)!.Value.Y;
        Assert.True(top >= caret.Bottom - 1, $"画像 {top}、参照の行 {caret}");
        // カーソルの止まる場所は、画像の前の 1 か所だけ
        screen.Press(PhysicalKey.End);
        Assert.Equal(end, screen.Editor.CaretOffset);
        Assert.Equal(caret, screen.InputClient.CursorRectangle);

        screen.Type("あ\nい");
        Assert.Same(source, Assert.Single(screen.Images).Source);
        for (var i = 0; i < 20 && screen.Editor.Text != original; i++) screen.Editor.Undo();
        screen.SaveAndVerify(null);
    }

    [AvaloniaTheory]
    [InlineData("../previews/missing.jpg")]
    [InlineData("../../outside.jpg")]
    [InlineData("https://example.com/a.jpg")]
    public void 許可しない画像は_理由だけを出す(string reference)
    {
        using var screen = new Screen("k03-images.md", $"# 題\n\n![図]({reference})\n\n後\n");
        Assert.Empty(screen.Images);
        Assert.DoesNotContain(screen.View.VisualLines.SelectMany(l => l.Elements), e => e is VisualLineLinkText);
        Assert.Contains(screen.View.GetVisualDescendants().OfType<TextBlock>(),
            t => t.Text?.StartsWith("［画像を表示しません：図］", StringComparison.Ordinal) == true);
        screen.PlaceCaretAfter("後");
        screen.Type("ろ");
        Assert.Contains(reference, screen.Editor.Text);
    }

    [AvaloniaFact]
    public void 画像の説明だけを変えると_読み直さずに案内と名前を新しくする()
    {
        using var screen = new Screen("k03-images.md", "![old](../previews/missing.jpg)\n");
        string Refusal() => Assert.Single(screen.View.GetVisualDescendants().OfType<TextBlock>(),
            t => t.Text?.StartsWith("［画像を表示しません", StringComparison.Ordinal) == true).Text!;
        Assert.StartsWith("［画像を表示しません：old］", Refusal());
        // ここで画像を置いても出てこなければ、読み直していない
        var previews = Path.Combine(screen.Area.WorkspaceFolder, "previews");
        File.Copy(Path.Combine(previews, "sample.jpg"), Path.Combine(previews, "missing.jpg"));
        screen.PlaceCaretAfter("![old");
        screen.Type("2");
        Assert.StartsWith("［画像を表示しません：old2］", Refusal());

        screen.Window.Save();
        File.WriteAllText(screen.PathOf("k01-live-preview.md"), "![前](../previews/sample.jpg)\n");
        screen.Select("k01-live-preview.md");
        var source = Assert.Single(screen.Images).Source;
        screen.PlaceCaretAfter("![前");
        screen.Type("後");
        var image = Assert.Single(screen.Images);
        Assert.Equal("画像：前後", Avalonia.Automation.AutomationProperties.GetName(image));
        Assert.Same(source, image.Source);
    }

    [AvaloniaFact]
    public void 変換中の文字はカーソルの位置に見え_原文には入らない()
    {
        using var screen = new Screen("k01-live-preview.md");
        var original = screen.Editor.Text;
        screen.PlaceCaretAfter(Before[..^1]);
        var client = screen.InputClient;
        Assert.True(client.SupportsPreedit);
        double End() // 行の終わりの位置。変換中の文字の分だけ右へ動く
        {
            var line = screen.View.GetOrConstructVisualLine(
                screen.Editor.Document.GetLineByOffset(screen.Editor.CaretOffset));
            return line.TextLines[0].WidthIncludingTrailingWhitespace;
        }
        var width = End();
        // 日本語の書体がない環境でも比べられるよう、同じ文字を原文に入れたときの幅を基準にする
        screen.Type("ひか");
        var typed = End();
        for (var i = 0; i < 5 && screen.Editor.Text != original; i++) screen.Editor.Undo();
        Screen.Settle();
        Assert.Equal(original, screen.Editor.Text);
        Assert.Equal(width, End());
        Assert.True(typed > width);
        client.SetPreeditText("ひか", 2);
        Screen.Settle();
        Assert.Equal(original, screen.Editor.Text);
        Assert.InRange(End(), typed - 1, typed + 1);
        client.SetPreeditText(null, null); // Esc での取り消し
        Screen.Settle();
        Assert.Equal(width, End());
        Assert.Equal(original, screen.Editor.Text);

        client.SetPreeditText("ひかり", 3);
        client.SetPreeditText(null, null);
        screen.Window.KeyTextInput("光");
        Screen.Settle();
        Assert.Equal(original.Replace(Before, Before[..^1] + "光。"), screen.Editor.Text);
        Assert.Equal("光。", screen.Editor.Text.Substring(screen.Editor.CaretOffset - 1, 2));
        screen.Editor.Undo();
        Assert.Equal(original, screen.Editor.Text);
    }

    [AvaloniaTheory]
    [InlineData("一行だけ", "一行だけ\n次")]
    [InlineData("　字下げ\r\n後\r\n", "　字下げ\r\n次\r\n後\r\n")]
    public void 改行は原稿に合わせ_前の行の空白を写さない(string content, string expected)
    {
        using var screen = new Screen("k01-live-preview.md", content);
        screen.PlaceCaretAfter(content.Split('\r')[0]);
        screen.Type("\n次");
        screen.Window.Save();
        Assert.Equal(expected, Encoding.UTF8.GetString(File.ReadAllBytes(screen.PathOf("k01-live-preview.md"))));
    }

    [AvaloniaFact]
    public void 付加情報とコードの中は飾らず_記号の途中では普通の文字に戻る()
    {
        using var screen = new Screen("k01-live-preview.md",
            "---\n# 付加: **あ**\n---\n\n本文\n\n~~~\n# コード\n~~~\n\n**強い**\n");
        foreach (var text in new[] { "付加", "あ", "本文", "コード" })
            Assert.Equal((16, FontWeight.Normal), screen.StyleOf(text));
        Assert.Equal(FontWeight.Bold, screen.StyleOf("強い").Weight);
        screen.PlaceCaretAfter("**強い*");
        screen.Press(PhysicalKey.Backspace);
        Assert.Equal(FontWeight.Normal, screen.StyleOf("強い").Weight);
        // 離れた行の記号を直すと、後ろの行の見え方も変わる
        screen.PlaceCaretAfter("本文\n\n~~~");
        screen.Press(PhysicalKey.Backspace);
        Assert.Equal(FontWeight.Bold, screen.StyleOf("コード").Weight);
    }

    [AvaloniaFact]
    public void 表示を切り替えても_ノートを移っても_未保存の内容を取り違えない()
    {
        using var screen = new Screen("k01-live-preview.md");
        screen.PlaceCaretAfter(Before);
        screen.Type("あ");
        var edited = screen.Editor.Text;
        screen.Toggle(false);
        Assert.Equal(edited, screen.Plain.Text);
        Assert.Equal(edited, screen.Window.Session!.Text);
        screen.Plain.Text = edited = edited.Replace("あ", "あい");
        Screen.Settle();
        screen.Toggle(true);
        Assert.Equal(edited, screen.Editor.Text);
        Assert.True(screen.Window.Session!.IsDirty);
        screen.Window.Save();
        screen.Select("k03-images.md");
        Assert.Equal(screen.Window.Session!.Text, screen.Editor.Text);
        Assert.False(screen.Window.Session!.IsDirty);
        Assert.False(screen.Editor.CanUndo); // 前のノートの内容には戻らない
        Assert.Equal(edited, File.ReadAllText(screen.PathOf("k01-live-preview.md")));
    }

    [AvaloniaTheory]
    [InlineData("A\n", "AB\n", false)]
    [InlineData("A\n", "A\n", true)]
    [InlineData("", "", false)]
    [InlineData("", "", true)]
    public void 同じ本文の別のノートに_試作の編集欄でも履歴を引き継がない(string first, string second, bool undone)
    {
        using var screen = new Screen("k01-live-preview.md", first, ("k03-images.md", second));
        screen.Editor.TextArea.Focus();
        screen.Editor.CaretOffset = first.TrimEnd('\n').Length;
        screen.Type("B");
        if (undone) screen.Press(PhysicalKey.Z, RawInputModifiers.Control);
        else if (second == "") screen.Press(PhysicalKey.Backspace);
        screen.Window.Save();
        Assert.Equal(second, File.ReadAllText(screen.PathOf("k01-live-preview.md")));

        screen.Select("k03-images.md");
        screen.Editor.TextArea.Focus();
        screen.Press(undone ? PhysicalKey.Y : PhysicalKey.Z, RawInputModifiers.Control);
        var dirty = screen.Window.Session!.IsDirty;
        screen.Window.Save();
        Assert.Equal(second, File.ReadAllText(screen.PathOf("k03-images.md")));
        Assert.False(dirty);
        Assert.False(screen.Editor.CanUndo);
        Assert.False(screen.Editor.CanRedo);
    }

    [AvaloniaFact]
    public void 同じノートを保存した後は_試作の編集欄でも取り消しとやり直しができる()
    {
        using var screen = new Screen("k01-live-preview.md");
        var original = screen.Editor.Text;
        screen.PlaceCaretAfter(Before);
        screen.Type("B");
        screen.Window.Save();
        var saved = screen.Editor.Text;
        screen.Press(PhysicalKey.Z, RawInputModifiers.Control);
        Assert.Equal(original, screen.Editor.Text);
        screen.Press(PhysicalKey.Y, RawInputModifiers.Control);
        Assert.Equal(saved, screen.Editor.Text);
    }

    /// <summary>
    /// 長文（2 万字）で、変換中の 1 文字を更新して描くまで。環境で大きく変わるので、値は出すだけで合否にしない。
    /// </summary>
    [AvaloniaFact]
    public void 長文で変換中の更新にかかる時間を標準の編集欄と並べて出す()
    {
        using var screen = new Screen("k04-long.md");
        double Median(Control focus, TextInputMethodClient client)
        {
            focus.Focus();
            var times = new List<double>();
            for (var i = 1; i <= 8; i++)
            {
                var clock = Stopwatch.StartNew();
                client.SetPreeditText(new string('あ', i), i);
                Screen.Settle();
                screen.Window.CaptureRenderedFrame()?.Dispose();
                times.Add(clock.Elapsed.TotalMilliseconds);
            }
            client.SetPreeditText(null, null);
            times.Sort();
            return (times[3] + times[4]) / 2;
        }
        screen.PlaceCaretAfter("\n100");
        screen.Editor.ScrollToLine(199);
        var inline = Median(screen.Editor.TextArea, screen.InputClient);
        screen.Toggle(false);
        screen.Plain.Focus();
        screen.Plain.CaretIndex = screen.Plain.Text!.IndexOf("\n100", StringComparison.Ordinal) + 4;
        Screen.Settle();
        var request = new TextInputMethodClientRequestedEventArgs
            { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
        screen.Plain.RaiseEvent(request);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"試作 {inline:0.0} ms、標準 {Median(screen.Plain, request.Client!):0.0} ms");
    }
}
