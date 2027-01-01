using Apeiron.App;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Apeiron.Tests;

/// <summary>変換中の文節の表示（技術検証）。IME の代わりに、IME が渡す値を入れて確かめる。</summary>
public class ImeClauseTests
{
    // 0 入力中　1 操作中（変換済み）　2 変換済み　3 操作中（未変換）
    [Theory]
    [InlineData("窓の光", new byte[] { 1, 1, 2 }, 0, 2, true)]
    [InlineData("窓の光", new byte[] { 2, 2, 1 }, 2, 1, true)]
    [InlineData("窓ひか", new byte[] { 2, 3, 3 }, 1, 2, true)]
    [InlineData("まどの", new byte[] { 0, 0, 0 }, 0, 0, true)]
    [InlineData("窓の光", new byte[] { 1, 2, 1 }, 0, 0, true)]
    [InlineData("窓の光", new byte[] { 1, 1 }, 0, 0, false)]
    [InlineData("窓の光", new byte[0], 0, 0, false)]
    public void 操作中の文節を読み取り_確かでなければ範囲なしにする(string text, byte[] attributes,
        int start, int length, bool has) =>
        Assert.Equal(new Composition(text, start, length, has), Composition.From(text, attributes));

    [AvaloniaTheory]
    [InlineData("sample-b", 1.0)]
    [InlineData("ノート", 1.0)]
    [InlineData("sample-b", 1.5)]
    public void 操作中の文節だけを濃い青で示し_移動と折り返しに追い_終われば消える(string title, double scale)
    {
        using var area = new TestArea();
        var window = new MainWindow { Width = 820, Height = 600 };
        window.OpenWorkspace(area.WorkspaceFolder);
        _ = window.ShowScreenAsync(photos: false);
        window.Show();
        window.SetRenderScaling(scale);
        var list = window.FindControl<ListBox>("Entries")!;
        list.SelectedItem = list.ItemsSource!.Cast<Entry>().First(e => e.Title == title);
        Dispatcher.UIThread.RunJobs();
        var editor = window.FindControl<TextBox>("Editor")!;
        editor.Focus();
        editor.CaretIndex = editor.Text!.Length;
        var before = editor.Text;
        var presenter = editor.GetVisualDescendants().OfType<TextPresenter>().Single();
        var clause = editor.GetVisualDescendants().OfType<ImeClause>().Single();
        // 1 行に収まらない長さにする
        const string text = "夕方の光がテーブルの端にだけ残っていたので少し引いて窓枠も入れることにした";

        void Compose(int start, int length)
        {
            var attributes = Enumerable.Repeat((byte)2, text.Length).ToArray();
            attributes.AsSpan(start, length).Fill(1);
            clause.Show(Composition.From(text, attributes));
            presenter.PreeditText = text;
            Dispatcher.UIThread.RunJobs();
        }

        Compose(0, 3);
        var first = clause.Areas();
        Assert.Single(first);
        Save(window, $"clause-{title}-{scale}-1");
        AssertBlue(window, clause, presenter, first);

        Compose(3, 2); // 次の文節へ
        var second = clause.Areas();
        Assert.True(second[0].X > first[0].X || second[0].Y > first[0].Y);
        AssertBlue(window, clause, presenter, second);

        Compose(3, 30); // 文節を伸ばし、行をまたぐ
        var wrapped = clause.Areas();
        Assert.True(wrapped.Select(a => a.Y).Distinct().Count() > 1);
        Save(window, $"clause-{title}-{scale}-2");
        AssertBlue(window, clause, presenter, wrapped);

        // 編集欄の文字と IME の知らせが食い違う間は示さない
        presenter.PreeditText = "別の文字";
        Assert.Empty(clause.Areas());

        // 確定や取消で変換が終わる
        presenter.PreeditText = null;
        clause.Show(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(clause.Areas());
        Assert.Equal(before, editor.Text);

        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>描いた画面の色で、示した範囲の中だけが濃い青になり、白い文字が重なることを確かめる。</summary>
    private static void AssertBlue(MainWindow window, ImeClause clause, TextPresenter presenter,
        IReadOnlyList<Rect> areas)
    {
        using var frame = window.CaptureRenderedFrame()!;
        var scale = window.RenderScaling;
        var origin = presenter.TranslatePoint(default, window)!.Value;
        int blue = 0, white = 0, outside = 0;
        using var buffer = frame.Lock();
        for (var y = 0; y < buffer.Size.Height; y++)
        for (var x = 0; x < buffer.Size.Width; x++)
        {
            var value = System.Runtime.InteropServices.Marshal.ReadInt32(buffer.Address, y * buffer.RowBytes + x * 4);
            var (b0, g, b2) = (value & 255, value >> 8 & 255, value >> 16 & 255);
            var (r, b) = buffer.Format == Avalonia.Platform.PixelFormat.Rgba8888 ? (b0, b2) : (b2, b0);
            var point = new Point((x + 0.5) / scale, (y + 0.5) / scale) - origin;
            var inside = areas.Any(a => a.Inflate(1 / scale).Contains(point));
            if ((r, g, b) == (0x17, 0x4E, 0xA6)) { if (inside) blue++; else outside++; }
            if (inside && (r, g, b) == (255, 255, 255)) white++;
        }
        Assert.Equal(0, outside);
        var size = areas.Sum(a => a.Width * a.Height) * scale * scale;
        Assert.InRange(blue / size, 0.4, 0.95);
        Assert.True(white > 20, $"白い文字が {white} 画素");
    }

    private static void Save(MainWindow window, string name)
    {
        if (Environment.GetEnvironmentVariable("APEIRON_SHOTS") is not { Length: > 0 } folder) return;
        using var frame = window.CaptureRenderedFrame();
        frame!.Save(Path.Combine(folder, name.Replace(" ", "") + ".png"), PngBitmapEncoderOptions.Default);
    }
}
