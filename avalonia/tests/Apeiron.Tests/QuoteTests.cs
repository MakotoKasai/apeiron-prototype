using System.Text.Json;
using Apeiron.App;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Apeiron.Tests;

/// <summary>K05。選んだ範囲にかかる行を引用にする。範囲と期待値は共通の samples/k05-quote.json。</summary>
public class QuoteTests
{
    private sealed class Screen : IDisposable
    {
        public TestArea Area { get; } = TestArea.ForK();
        public MainWindow Window { get; } = new();
        public TextBox Editor => Window.FindControl<TextBox>("Editor")!;
        public Button Quote => Window.FindControl<Button>("QuoteButton")!;

        public Screen(string note)
        {
            Window.OpenWorkspace(Area.WorkspaceFolder);
            _ = Window.ShowScreenAsync(photos: false);
            Window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.True(Window.OpenNote(note));
            Editor.Focus();
            Dispatcher.UIThread.RunJobs();
        }

        public void Select(int start, int end) => (Editor.SelectionStart, Editor.SelectionEnd) = (start, end);

        /// <summary>作者と同じように、マウスで 1 回押す。</summary>
        public void ClickQuote()
        {
            var at = Quote.TranslatePoint(new Point(Quote.Bounds.Width / 2, Quote.Bounds.Height / 2), Window)!.Value;
            Window.MouseDown(at, MouseButton.Left);
            Window.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        public void SaveAndVerify(string? state)
        {
            Window.Save();
            string[] command = ["k-verify", "--candidate", "avalonia", .. state is null ? [] : new[] { "--state", state }];
            var (code, output) = Area.Run(command);
            Assert.True(code == 0, output);
        }

        public void Dispose()
        {
            Window.AllowClose();
            Window.Close();
            Area.Dispose();
        }
    }

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var item in Sample())
        foreach (var newline in new[] { "lf", "crlf" })
            data.Add(item.GetProperty("id").GetString()!, newline);
        return data;
    }

    private static IEnumerable<JsonElement> Sample() => JsonDocument.Parse(File.ReadAllText(
            Path.Combine(TestArea.Repository, "shared/test-data/samples/k05-quote.json")))
        .RootElement.GetProperty("cases").EnumerateArray();

    [AvaloniaTheory]
    [MemberData(nameof(Cases))]
    public void 選んだ範囲の行が引用になり_1回の取り消しで元のバイト列に戻る(string id, string newline)
    {
        var item = Sample().Single(c => c.GetProperty("id").GetString() == id);
        var ending = item.GetProperty("trailing_newline").GetBoolean() ? "" : "-no-final-newline";
        using var screen = new Screen($"k05-quote-{newline}{ending}.md");
        var before = screen.Editor.Text;
        screen.Select(item.GetProperty("start").GetInt32(), item.GetProperty("end").GetInt32());
        Assert.Equal(item.GetProperty("selected").GetString(), screen.Editor.SelectedText);

        screen.ClickQuote();
        Assert.Equal(item.GetProperty("after").GetString(), screen.Editor.Text);
        Assert.True(screen.Editor.IsFocused);
        screen.SaveAndVerify($"k05-{id}-{newline}");

        screen.Editor.Undo();
        Assert.Equal(before, screen.Editor.Text);
        screen.SaveAndVerify(null);
    }

    [AvaloniaFact]
    public void 逆向きに選んでも同じで_直前に打った文字は取り消しで消えず_もう一度押すと1段深くなる()
    {
        using var screen = new Screen("k05-quote-lf.md");
        screen.Editor.CaretIndex = screen.Editor.Text!.IndexOf("椅子は", StringComparison.Ordinal);
        screen.Window.KeyTextInput("古い");
        Dispatcher.UIThread.RunJobs();
        var typed = screen.Editor.Text!;
        var line = typed.IndexOf("古い椅子", StringComparison.Ordinal);
        screen.Select(line + 4, line + 1);
        screen.ClickQuote();
        var once = typed.Insert(line, "> ");
        Assert.Equal(once, screen.Editor.Text);
        screen.ClickQuote();
        Assert.Equal(typed.Insert(line, "> > "), screen.Editor.Text);
        screen.Editor.Undo();
        Assert.Equal(once, screen.Editor.Text);
        screen.Editor.Undo();
        Assert.Equal(typed, screen.Editor.Text);
    }

    [AvaloniaFact]
    public void 選択なし_変換中_付加情報では何も変えず_メモではボタンを出さない()
    {
        using var screen = new Screen("k02-wiki-link.md");
        var before = screen.Editor.Text!;
        screen.ClickQuote();
        Assert.Contains("選んでください", screen.Window.FindControl<TextBlock>("Message")!.Text);
        screen.Select(0, before.Length);
        screen.ClickQuote();
        Assert.Contains("付加情報", screen.Window.FindControl<TextBlock>("Message")!.Text);

        var presenter = screen.Editor.GetVisualDescendants().OfType<TextPresenter>().Single();
        screen.Select(before.Length - 3, before.Length);
        presenter.PreeditText = "へんかん";
        screen.ClickQuote();
        Assert.Equal("へんかん", presenter.PreeditText);
        Assert.Equal(before, screen.Editor.Text);
        screen.SaveAndVerify(null);

        screen.Window.OpenForTyping();
        Assert.False(screen.Quote.IsVisible);
    }
}
