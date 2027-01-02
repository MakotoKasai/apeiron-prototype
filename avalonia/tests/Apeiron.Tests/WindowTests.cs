using Apeiron.App;
using Apeiron.Core;
using Apeiron.Tests;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

[assembly: AvaloniaTestApplication(typeof(TestApp))]

namespace Apeiron.Tests;

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App.App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>画面を通した操作。窓は表示しない方式で動かす。</summary>
public class WindowTests
{
    private sealed class Screen : IDisposable
    {
        public TestArea Area { get; } = new();
        public MainWindow Window { get; }
        public Queue<LeaveChoice> Answers { get; } = new();
        public List<string> Notices { get; } = [];
        public bool Closed { get; private set; }

        public Screen(Action<SavePoint>? at = null, Action<TestArea>? prepare = null)
        {
            Window = new MainWindow
            {
                SaveCheckpoint = at,
                AskLeave = _ => Task.FromResult(Answers.Dequeue()),
                Notify = message => { Notices.Add(message); return Task.CompletedTask; },
            };
            Window.Closed += (_, _) => Closed = true;
            prepare?.Invoke(Area);
            Window.OpenWorkspace(Area.WorkspaceFolder);
            _ = Window.ShowScreenAsync(photos: false);
            Window.Show();
            Settle();
        }

        public T Find<T>(string name) where T : Control => Window.FindControl<T>(name)!;
        public TextBox Editor => Find<TextBox>("Editor");
        public Entry? Selected => Find<ListBox>("Entries").SelectedItem as Entry;
        public string Message => Find<TextBlock>("Message").Text ?? "";
        public static void Settle() => Dispatcher.UIThread.RunJobs();

        public void Select(string title, string detail = "")
        {
            var list = Find<ListBox>("Entries");
            list.SelectedItem = list.ItemsSource!.Cast<Entry>()
                .Single(e => e.Title == title && e.Detail.Contains(detail));
            Settle();
        }

        public void Type(string text)
        {
            Editor.Focus();
            Editor.CaretIndex = Editor.Text!.Length;
            Window.KeyTextInput(text);
            Settle();
        }

        public void Dispose()
        {
            Answers.Enqueue(LeaveChoice.Discard);
            if (!Closed) Window.Close();
            Settle();
            Area.Dispose();
        }
    }

    /// <summary>本文が同じ 2 件の間で、取り消しもやり直しも、もう一方の履歴を使わない。</summary>
    [AvaloniaTheory]
    [InlineData("A\n", "AB\n", false)]
    [InlineData("A\n", "A\n", true)]
    [InlineData("", "", false)]
    [InlineData("", "", true)]
    public void 同じ本文の別のノートに_取り消しとやり直しの履歴を引き継がない(
        string first, string second, bool undone)
    {
        using var screen = new Screen(prepare: area =>
        {
            File.WriteAllText(Path.Combine(area.WorkspaceFolder, "notes", "x1.md"), first);
            File.WriteAllText(Path.Combine(area.WorkspaceFolder, "notes", "x2.md"), second);
        });
        string Saved(string name) => File.ReadAllText(Path.Combine(screen.Area.WorkspaceFolder, "notes", name));
        void Press(PhysicalKey key)
        {
            screen.Window.KeyPressQwerty(key, RawInputModifiers.Control);
            screen.Window.KeyReleaseQwerty(key, RawInputModifiers.Control);
            Screen.Settle();
        }

        screen.Select("ノート", "x1.md");
        screen.Editor.Focus();
        screen.Editor.CaretIndex = first.TrimEnd('\n').Length;
        screen.Window.KeyTextInput("B");
        Screen.Settle();
        if (undone) Press(PhysicalKey.Z); // やり直しの履歴が残る
        else if (second == "") // 消して空に戻す。取り消しの履歴が残る
        {
            screen.Window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
            screen.Window.KeyReleaseQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
            Screen.Settle();
        }
        screen.Window.Save();
        Assert.Equal(second, Saved("x1.md"));

        screen.Select("ノート", "x2.md");
        screen.Editor.Focus();
        Press(undone ? PhysicalKey.Y : PhysicalKey.Z);
        var dirty = screen.Window.Session!.IsDirty;
        screen.Window.Save();
        Assert.Equal(second, Saved("x2.md"));
        Assert.False(dirty);
        Assert.False(screen.Editor.CanUndo);
        Assert.False(screen.Editor.CanRedo);
        Assert.Equal(second, Saved("x1.md"));
    }

    [AvaloniaFact]
    public void 同じノートを保存した後は_取り消しとやり直しができる()
    {
        using var screen = new Screen();
        screen.Select("ノート", "sample.md");
        var original = screen.Editor.Text!;
        screen.Editor.Focus();
        screen.Editor.CaretIndex = original.Length - 1; // 末尾の改行の前
        screen.Window.KeyTextInput("B");
        Screen.Settle();
        screen.Window.Save();
        var saved = screen.Editor.Text!;
        Assert.NotEqual(original, saved);
        for (var i = 0; i < 3 && screen.Editor.Text != original; i++) screen.Editor.Undo();
        Assert.Equal(original, screen.Editor.Text);
        Assert.True(screen.Editor.CanRedo);
        for (var i = 0; i < 3 && screen.Editor.Text != saved; i++) screen.Editor.Redo();
        Assert.Equal(saved, screen.Editor.Text);
    }

    [AvaloniaFact]
    public async Task 写真を選ぶと対応するメモだけが出て_メモのない写真では前のメモが残らない()
    {
        using var screen = new Screen();
        Assert.Equal("窓のひかり\n", screen.Editor.Text);
        screen.Select("sample-b");
        Assert.Equal("構図を変える\n", screen.Editor.Text);
        Assert.Equal("構図を変える", screen.Find<SelectableTextBlock>("Original").Text);
        screen.Select("sample-c");
        Assert.Equal("", screen.Editor.Text);
        Assert.True(screen.Editor.IsReadOnly);
        Assert.False(screen.Find<StackPanel>("OriginalPanel").IsVisible);
        var photo = screen.Find<PhotoView>("RecordPhoto");
        for (var i = 0; i < 200 && photo.Image.Source is null; i++)
        {
            await Task.Delay(20);
            Screen.Settle();
        }
        Assert.True(photo.Image.Placement.Width > 0);
        Assert.Equal(90, photo.Image.Degrees);
    }

    [AvaloniaFact]
    public void 入力して保存し_開き直すと一致する()
    {
        using var screen = new Screen();
        screen.Select("sample-b");
        screen.Type("窓の光");
        screen.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None); // 確定後の改行
        screen.Type("保留");
        Assert.Equal("構図を変える\n窓の光\n保留", screen.Editor.Text);
        Assert.Contains("未保存", screen.Find<TextBlock>("DirtyState").Text);
        Assert.EndsWith("構図を変える\n", screen.Area.Text($"memos/{TestArea.MemoB}"));
        Screen.Settle();
        screen.Window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control);
        Screen.Settle();
        Assert.Equal("保存済み", screen.Find<TextBlock>("DirtyState").Text);

        var reopened = new MainWindow();
        reopened.OpenWorkspace(screen.Area.WorkspaceFolder);
        reopened.FindControl<ListBox>("Entries")!.SelectedIndex = 1;
        Screen.Settle();
        Assert.Equal("構図を変える\n窓の光\n保留\n", reopened.FindControl<TextBox>("Editor")!.Text);
    }

    private static string[] Results(Screen screen) => screen.Find<ListBox>("Entries").ItemsSource!
        .Cast<Entry>().Select(e => e.Title).ToArray();

    private static void Search(Screen screen, string term)
    {
        var box = screen.Find<TextBox>("SearchBox");
        box.Text = term;
        box.Focus();
        screen.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Screen.Settle();
    }

    [AvaloniaFact]
    public void 保存した本文をメモの検索で見つけ_結果から写真を開ける()
    {
        using var screen = new Screen();
        screen.Select("sample-a");
        screen.Editor.Text = "窓の光";
        Screen.Settle();
        Search(screen, "光");
        Assert.Empty(Results(screen)); // 保存する前の編集は対象にしない
        Assert.Equal("窓の光", screen.Editor.Text);
        screen.Window.Save();
        Screen.Settle();
        Assert.Equal(["sample-a"], Results(screen)); // 保存すると、絞り込みの結果も新しくなる

        // P04 の 3 語。原文だけに残る「ひかり」は 0 件
        Search(screen, "構図");
        Assert.Equal(["sample-b"], Results(screen));
        Assert.Equal("「構図」1 件", screen.Find<TextBlock>("SearchState").Text);
        screen.Select("sample-b");
        Assert.Equal("構図を変える\n", screen.Editor.Text);
        Assert.Equal("sample-b.jpg", screen.Window.Enlarged.Current.Photo!.FileName);
        Search(screen, "ひかり");
        Assert.Empty(Results(screen));
        Assert.Equal("「ひかり」0 件", screen.Find<TextBlock>("SearchState").Text);
        foreach (var literal in new[] { "%", "_", "'" }) // 記号も、そのままの文字として探す
        {
            Search(screen, literal);
            Assert.Empty(Results(screen));
        }
        Search(screen, " ");
        Assert.Equal(5, Results(screen).Length);
        Assert.Equal("sample-b", screen.Selected!.Title);
    }

    [AvaloniaFact]
    public void 索引を更新できない間は_保存済みの本文を直接検索し_直れば通常の検索に戻る()
    {
        using var screen = new Screen();
        var index = Path.Combine(screen.Area.WorkspaceFolder, ".apeiron", "database", "index.sqlite3");
        void Sql(string command)
        {
            using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={index};Pooling=False");
            db.Open();
            using var sql = db.CreateCommand();
            sql.CommandText = command;
            sql.ExecuteNonQuery();
        }
        // 前の内容を読めるが、作り直せない状態。ファイルの権限と違い、管理者として動く環境でも効く
        Sql("ALTER TABLE memos RENAME TO old; CREATE VIEW memos AS SELECT * FROM old");
        screen.Select("sample-a");
        screen.Editor.Text = screen.Editor.Text!.Replace("窓のひかり", "窓の光");
        screen.Window.Save();
        Screen.Settle();
        Assert.Contains("索引を作れませんでした", screen.Find<TextBlock>("Warnings").Text);
        Search(screen, "光");
        Assert.Equal(["sample-a"], Results(screen));
        Search(screen, "ひかり"); // 古い索引と、取り込んだときの原文には残っている
        Assert.Empty(Results(screen));
        screen.Editor.Text += "未保存の語";
        Screen.Settle();
        Search(screen, "未保存の語");
        Assert.Empty(Results(screen));
        screen.Window.Save();
        Screen.Settle();
        Assert.Equal(["sample-a"], Results(screen));

        // 開いているフォルダの外のメモは、索引がなくても結果に出さない
        foreach (var (folder, found) in new (string, string[])[]
                 {
                     (Directory.CreateDirectory(Path.Combine(screen.Area.Root, "other")).FullName, []),
                     (Path.Combine(screen.Area.Root, "avalonia", "photos"), ["sample-b"]),
                 })
        {
            screen.Window.PickFolder = () => Task.FromResult<string?>(folder);
            Assert.Null(screen.Window.OpenPhotosAsync().GetAwaiter().GetResult());
            screen.Window.ShowScreenAsync(photos: false).GetAwaiter().GetResult();
            Search(screen, "構図");
            Assert.Equal(found, Results(screen));
        }
        Sql("DROP VIEW memos; ALTER TABLE old RENAME TO memos");

        // 次に作り直せたら、索引での検索に戻る
        Search(screen, "未保存の語");
        screen.Select("sample-a");
        screen.Editor.Text = screen.Editor.Text!.Replace("未保存の語", "直った語");
        screen.Window.Save();
        Screen.Settle();
        Assert.False(screen.Find<Control>("WarningPanel").IsVisible);
        Sql("DELETE FROM memos WHERE body LIKE '%直った語%'"); // 索引を使っていることの確認
        Search(screen, "直った語");
        Assert.Empty(Results(screen));
        Search(screen, "構図");
        Assert.Equal(["sample-b"], Results(screen));
    }

    [AvaloniaFact]
    public void 未保存のまま検索の結果を開くと_先に確認する()
    {
        using var screen = new Screen();
        screen.Select("sample-a");
        screen.Type("追記");
        Search(screen, "構図");
        Assert.Contains("追記", screen.Editor.Text);
        screen.Answers.Enqueue(LeaveChoice.Cancel);
        screen.Select("sample-b");
        Assert.Contains("追記", screen.Editor.Text);
        Assert.Null(screen.Selected);
        screen.Answers.Enqueue(LeaveChoice.Discard);
        screen.Select("sample-b");
        Assert.Equal("構図を変える\n", screen.Editor.Text);
    }

    [AvaloniaFact]
    public void 編集欄の左右キーでは写真が切り替わらない()
    {
        using var screen = new Screen();
        screen.Select("sample-b");
        screen.Editor.Focus();
        foreach (var key in new[] { PhysicalKey.ArrowRight, PhysicalKey.ArrowLeft })
            screen.Window.KeyPressQwerty(key, RawInputModifiers.None);
        Screen.Settle();
        Assert.Equal("sample-b", screen.Selected!.Title);
    }

    [AvaloniaTheory]
    [InlineData("sample-b", "ノート", "sample.md")]
    [InlineData("ノート", "sample-b", "")]
    public void 未保存の切り替えでキャンセル_破棄_保存を選べる(string from, string to, string detail)
    {
        using var screen = new Screen();
        void Back() => screen.Select(from, from == "ノート" ? "sample.md" : "");
        Back();
        var before = screen.Editor.Text!;

        screen.Type("追記");
        screen.Answers.Enqueue(LeaveChoice.Cancel);
        screen.Select(to, detail);
        Assert.Equal(from, screen.Selected!.Title);
        Assert.Equal(before + "追記", screen.Editor.Text);

        screen.Answers.Enqueue(LeaveChoice.Discard);
        screen.Select(to, detail);
        Assert.Equal(to, screen.Selected!.Title);
        Back();
        Assert.Equal(before, screen.Editor.Text);

        screen.Type("追記");
        screen.Answers.Enqueue(LeaveChoice.Save);
        screen.Select(to, detail);
        Assert.Equal(to, screen.Selected!.Title);
        Back();
        Assert.Equal(before + "追記\n", screen.Editor.Text);
    }

    [AvaloniaTheory]
    [InlineData("sample-b")]
    [InlineData("ノート")]
    public void 閉じるときも確認し_保存に失敗したら閉じない(string title)
    {
        var fail = true;
        using var screen = new Screen(at =>
        {
            if (fail && at == SavePoint.WritingTemp) throw new IOException("disk full");
        });
        screen.Select(title, title == "ノート" ? "sample.md" : "");
        screen.Type("追記");
        var edited = screen.Editor.Text;

        foreach (var answer in new[] { LeaveChoice.Cancel, LeaveChoice.Save })
        {
            screen.Answers.Enqueue(answer);
            screen.Window.Close();
            Screen.Settle();
            Assert.False(screen.Closed);
            Assert.Equal(edited, screen.Editor.Text);
        }
        Assert.Contains("保存できませんでした", Assert.Single(screen.Notices));
        Assert.Contains("未保存", screen.Find<TextBlock>("DirtyState").Text);

        fail = false;
        screen.Answers.Enqueue(LeaveChoice.Save);
        screen.Window.Close();
        Screen.Settle();
        Assert.True(screen.Closed);
        Assert.Contains("追記", screen.Area.Text(title == "ノート"
            ? "notes/sample.md" : $"memos/{TestArea.MemoB}"));
    }

    [AvaloniaTheory]
    [InlineData("sample-b", $"memos/{TestArea.MemoB}")]
    [InlineData("ノート", "notes/sample.md")]
    public void 競合したら保存先を知らせ_外部の変更を読み直す(string title, string path)
    {
        using var screen = new Screen();
        screen.Select(title, title == "ノート" ? "sample.md" : "");
        screen.Type("アプリの編集");
        File.AppendAllText(screen.Area.PathOf(path), "外部の追記\n");
        screen.Window.Save();
        Screen.Settle();
        var conflict = path[..^3] + ".conflict-1.md";
        Assert.Contains(conflict, screen.Message);
        Assert.Contains(conflict, screen.Find<SelectableTextBlock>("Warnings").Text);
        Assert.EndsWith("外部の追記\n", screen.Editor.Text);
        Assert.Contains("アプリの編集", screen.Area.Text(conflict));
        Assert.Equal("保存済み", screen.Find<TextBlock>("DirtyState").Text);
    }

    [AvaloniaFact]
    public void 離れるときの保存が競合したら_知らせてから切り替える()
    {
        using var screen = new Screen();
        screen.Select("sample-b");
        screen.Type("アプリの編集");
        File.AppendAllText(screen.Area.PathOf($"memos/{TestArea.MemoB}"), "外部\n");
        screen.Answers.Enqueue(LeaveChoice.Save);
        screen.Select("sample-a");
        Assert.Contains(".conflict-1.md", Assert.Single(screen.Notices));
        Assert.Equal("sample-a", screen.Selected!.Title);
        Assert.Equal("窓のひかり\n", screen.Editor.Text);
    }

    [AvaloniaFact]
    public void 競合ファイルも書けなければ_編集内容を残して画面を離れない()
    {
        using var screen = new Screen(at =>
        {
            if (at == SavePoint.WritingConflict) throw new IOException("disk full");
        });
        screen.Select("sample-b");
        screen.Type("アプリの編集");
        File.AppendAllText(screen.Area.PathOf($"memos/{TestArea.MemoB}"), "外部\n");
        screen.Answers.Enqueue(LeaveChoice.Save);
        screen.Select("sample-a");
        Assert.Equal("sample-b", screen.Selected!.Title);
        Assert.EndsWith("アプリの編集", screen.Editor.Text);
        Assert.Contains("未保存", screen.Find<TextBlock>("DirtyState").Text);
    }

    private static string AllText(Panel panel) => string.Join("\n", panel.GetVisualDescendants()
        .OfType<TextBlock>().Select(t => t.Inlines is { Count: > 0 } ? t.Inlines.Text : t.Text));

    [AvaloniaFact]
    public async Task ノートのプレビューに見出し_箇条書き_画像と未対応の記法が出る()
    {
        using var screen = new Screen();
        screen.Select("ノート", "sample.md");
        screen.Editor.Text = screen.Editor.Text!.Replace("光の入る範囲を変えた。", "## 理由\n\n- 窓の光\n1. 影");
        Screen.Settle();
        await Task.Delay(600);
        Screen.Settle();
        var preview = screen.Find<StackPanel>("Preview");
        var text = AllText(preview);
        foreach (var expected in new[] { "撮影の振り返り", "理由", "窓の光", "影",
                     "[[試験ノート_12345678|参照先]]", "![[未対応の埋め込み]]" })
            Assert.Contains(expected, text);
        Assert.DoesNotContain("future_field", text);
        var image = Assert.Single(preview.GetVisualDescendants().OfType<Image>());
        Assert.Equal(new PixelSize(800, 600), ((Bitmap)image.Source!).PixelSize);
    }

    [AvaloniaFact]
    public void 外部参照のノートでは許可された画像だけを読み_スクリプトは文字で見せる()
    {
        using var screen = new Screen();
        var source = File.ReadAllText(
            Path.Combine(screen.Area.Root, "avalonia", "faults", "external-refs.md"));
        var reads = new List<string>();
        var images = new PreviewImages(screen.Area.WorkspaceFolder, path =>
        {
            reads.Add(Path.GetFileName(path));
            return File.ReadAllBytes(path);
        });
        // 共有パスは実際の試験データに書かれていないので、読む処理を差し替えたここでだけ加える
        source += "\n![共有](<\\\\\\\\apeiron-test.invalid\\\\share\\\\x.jpg>)\n"
                  + "![共有](//apeiron-test.invalid/share/x.jpg)\n";
        var panel = new StackPanel();
        var window = new Window { Content = panel, Title = "確認" };
        NotePreview.Render(panel, source, images, "notes");
        window.Show();
        Screen.Settle();
        Assert.Equal(["sample.jpg"], reads);
        Assert.Single(panel.GetVisualDescendants().OfType<Image>());
        var text = AllText(panel);
        Assert.Contains("<script>", text);
        Assert.Equal(7, text.Split("画像を表示しません").Length - 1);
        Assert.Equal("確認", window.Title);
        window.Close();
    }
}
