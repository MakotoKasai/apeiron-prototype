using System.Diagnostics;
using System.Text.Json;
using Apeiron.App;
using Apeiron.Core;
using Apeiron.Probe;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Apeiron.Tests;

/// <summary>
/// 性能の測定が、決めた形式で、決めた回数だけ、正しい内容の描画を記録すること。
/// ここで出る時間は画面のない環境のもので、性能の値としては使わない。
/// </summary>
public class MeasurementTests
{
    /// <summary>窓へ直接キーを届ける。編集欄では、ローマ字入力の IME の代わりに変換中の文字を出す。</summary>
    private sealed class FakeKeyboard(MainWindow window) : IKeyboard
    {
        private string _typed = "";
        public bool IsReady { get; set; } = true;
        public Func<string, string> Convert { get; init; } = text => text;

        /// <summary>スペースを押すたびに出る候補。届くまでの遅れも付けられる。</summary>
        public string[] Candidates { get; init; } = ["光"];
        public int ConvertDelayMs { get; init; }
        private int _next;
        public List<Key> Sent { get; } = [];

        public void TurnOnIme() => ImeTurned = true;
        public void RestoreIme() => ImeTurned = false;
        public bool ImeTurned { get; private set; }

        public void Send(Key key, bool down)
        {
            if (!down) return;
            Sent.Add(key);
            Dispatcher.UIThread.Post(() => Receive(key));
        }

        // 実際の ATOK は、かなになる前の英字を全角で出す
        private static string FullWidth(string text) => string.Concat(text.Select(
            c => c is >= 'a' and <= 'z' ? (char)(c + 0xFEE0) : c));

        private void Receive(Key key)
        {
            var editor = window.FindControl<TextBox>("Editor")!;
            if (!editor.IsFocused)
            {
                window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
                return;
            }
            var presenter = editor.GetVisualDescendants().OfType<TextPresenter>().Single();
            switch (key)
            {
                case Key.Space:
                    var candidate = Candidates[_next++ % Candidates.Length];
                    DispatcherTimer.RunOnce(() => presenter.PreeditText = candidate,
                        TimeSpan.FromMilliseconds(ConvertDelayMs));
                    break;
                case Key.Escape: (_typed, presenter.PreeditText) = ("", null); break;
                case Key.Enter:
                    _next = 0;
                    var text = presenter.PreeditText;
                    (_typed, presenter.PreeditText) = ("", null);
                    window.KeyTextInput(text!);
                    break;
                default:
                    _typed += char.ToLowerInvariant(key.ToString()[0]);
                    presenter.PreeditText = Convert(FullWidth(
                        _typed == "a" ? "あ" : Measurement.Composed[_typed.Length - 1]));
                    break;
            }
        }
    }

    private sealed class Run : IDisposable
    {
        private readonly string _raw = Directory.CreateTempSubdirectory("apeiron-raw-").FullName;
        public TestArea Area { get; } = new();
        public string Log => Path.Combine(Area.Root, "log.csv");
        public string[][] Rows => File.ReadAllLines(Log).Skip(1).Select(l => l.Split(',')).ToArray();

        public Run(int photos)
        {
            var image = File.ReadAllBytes(Path.Combine(Area.Root, "avalonia", "photos", "sample-a.jpg"));
            for (var i = 1; i <= photos; i++)
                File.WriteAllBytes(Path.Combine(_raw, $"SECRET{i}.ARW"), FakeArw.Build(image, 1));
        }

        /// <summary>結果の概要の error を返す。</summary>
        public async Task<string?> GoAsync(MeasureStep[] steps, Func<MainWindow, FakeKeyboard>? keyboard = null,
            int prefetch = 2, Action<Photo>? before = null, string? database = null)
        {
            var job = new MeasureJob
            {
                Log = Log, Photos = _raw, Database = database, Prefetch = prefetch, Steps = steps,
                LaunchedMs = (DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds,
                Expected = JsonDocument.Parse(File.ReadAllText(Path.Combine(TestArea.Repository,
                        "shared/test-data/samples/search-expected.json"))).RootElement.GetProperty("terms").EnumerateArray()
                    .Select(t => new ExpectedHits(t.GetProperty("term").GetString()!, t.GetProperty("count").GetInt32(),
                        t.GetProperty("ids_sha256").GetString()!)).ToArray(),
                Conditions = new()
                {
                    ["data_origin"] = "synthetic", ["commit"] = "0000000", ["build"] = "release",
                    ["os"] = "Linux 0", ["drive"] = "ssd", ["phase"] = "redisplay", ["os_cache"] = "warm", ["run"] = "1",
                },
            };
            var window = new MainWindow(prefetch) { BeforePhotoLoad = before };
            window.OpenWorkspace(Area.WorkspaceFolder);
            window.Show();
            var run = new Measurement(window, job, keyboard?.Invoke(window) ?? new FakeKeyboard(window)).RunAsync();
            var limit = Stopwatch.StartNew();
            while (!run.IsCompleted)
            {
                Assert.True(limit.Elapsed.TotalSeconds < 60, "測定が終わらない");
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(2);
            }
            window.Close(); // 未保存の確認が出れば閉じない
            Assert.False(window.IsVisible);
            var error = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(Log, ".json")))
                .RootElement.GetProperty("error").GetString();
            Assert.Equal(error is null, await run);
            return error;
        }

        public void Dispose()
        {
            Directory.Delete(_raw, recursive: true);
            Area.Dispose();
        }
    }

    private static MeasureStep Typing(string kind, bool loading = false) =>
        new("B04", RepeatMs: 60, InputKind: kind, Loading: loading);

    private const int Metric = 12, Prefetch = 15, Kind = 20, Loading = 21, Trial = 23, Status = 24, Started = 25, Ended = 26;

    [AvaloniaFact]
    public async Task 起動から検索までを測り_共通の集計が受け取れる形で記録する()
    {
        using var run = new Run(photos: 4);
        Assert.Equal(0, run.Area.Run("search-db", "--candidate", "avalonia").Code);
        var database = Path.Combine(run.Area.Root, "avalonia", "search", "memos-100k.sqlite3");
        var before = (File.GetLastWriteTimeUtc(database), new FileInfo(database).Length);
        var memo = run.Area.Bytes($"memos/{TestArea.MemoA}");
        Assert.Null(await run.GoAsync(
        [
            new("B01"), new("B02"), new("B03"), new("B03", "hold", 33, 250), new("pass"), new("search"), new("extract"),
            Typing("composing"), Typing("composing", true), Typing("committed"), Typing("committed", true), new("B05"),
        ], database: database));

        var rows = run.Rows;
        Assert.All(rows, r => Assert.Equal("ok", r[Status]));
        Assert.All(rows, r => Assert.True(double.Parse(r[Ended]) >= double.Parse(r[Started])));
        Assert.Equal(2 + 3 + 3 + 3 + 4 * 20 + 2 * 20, rows.Length); // 準備の一巡と 4 語の検索は記録しない
        Assert.Equal(before, (File.GetLastWriteTimeUtc(database), new FileInfo(database).Length));
        Assert.Equal(memo, run.Area.Bytes($"memos/{TestArea.MemoA}")); // 打った文を保存しない
        Assert.DoesNotContain("SECRET", File.ReadAllText(run.Log));
        Assert.DoesNotContain("光", File.ReadAllText(run.Log));
        Assert.Equal(5, File.ReadAllLines(Path.ChangeExtension(run.Log, ".extract.csv")).Length);

        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3") { RedirectStandardError = true };
        foreach (var arg in new[] { Path.Combine(TestArea.Repository, "benchmarks/summarize.py"), run.Log, "--photos", "4",
                     "--out", Path.Combine(run.Area.Root, "summary.csv") }) start.ArgumentList.Add(arg);
        using var summary = Process.Start(start)!;
        var error = await summary.StandardError.ReadToEndAsync();
        await summary.WaitForExitAsync();
        Assert.True(summary.ExitCode == 0, error);
    }

    [AvaloniaFact]
    public async Task 描かれる前に次へ移った写真を_未描画として残し_別の写真の描画で埋めない()
    {
        using var run = new Run(photos: 8);
        var slow = false;
        Assert.Null(await run.GoAsync([new("open"), new("B03", "hold", 20, 20)], prefetch: 0,
            keyboard: window => { window.KeyReceived += _ => slow = true; return new FakeKeyboard(window); },
            before: _ => { if (slow) Thread.Sleep(150); }));
        var rows = run.Rows;
        Assert.Equal(7, rows.Length);
        Assert.All(rows, r => Assert.Equal("0", r[Prefetch]));
        Assert.Equal("ok", rows[^1][Status]);
        Assert.Equal("undrawn", rows[1][Status]);
        Assert.Equal("", rows[1][Ended]);
        Assert.NotEqual("", rows[1][Started]);
        Assert.Equal(Enumerable.Range(1, 7).Select(i => $"{i}"), rows.Select(r => r[Trial]));
    }

    [AvaloniaFact]
    public async Task 変換中の文字が違えば失敗とし_窓が切り替わればキーを送らずに止める()
    {
        using var run = new Run(photos: 2);
        Assert.Null(await run.GoAsync([new("open"), Typing("composing")], window => new FakeKeyboard(window)
            { Convert = text => text == "ひか" ? "比か" : text }));
        Assert.Equal(["4"], run.Rows.Where(r => r[Status] == "failed").Select(r => r[Trial]));

        File.Delete(run.Log);
        FakeKeyboard? keyboard = null;
        var error = await run.GoAsync([new("open"), new("B03", RepeatMs: 20), Typing("composing")], window =>
        {
            keyboard = new FakeKeyboard(window);
            window.KeyReceived += _ => keyboard.IsReady = false;
            return keyboard;
        });
        // 2 枚なので 1 打で終わり、次の測定に入る前に止まる
        Assert.Contains("別の窓", error);
        Assert.Equal([Key.Right], keyboard!.Sent);
        Assert.False(File.Exists(run.Log)); // 途中までの記録を、測定の結果として残さない
    }

    [AvaloniaFact]
    public async Task 変換の候補が遅れて届いても_光を通り過ぎずに確定し_出なければ候補を知らせる()
    {
        using var run = new Run(photos: 2);
        Assert.Null(await run.GoAsync([new("open"), new("B04", RepeatMs: 20, InputKind: "committed")],
            window => new FakeKeyboard(window) { Candidates = ["ひかり", "光", "ヒカリ"], ConvertDelayMs = 60 }));
        Assert.Equal(20, run.Rows.Count(r => r[Status] == "ok"));
        File.Delete(run.Log);

        FakeKeyboard? keyboard = null;
        var error = await run.GoAsync([new("open"), new("B04", RepeatMs: 5, InputKind: "committed")],
            window => keyboard = new FakeKeyboard(window) { Candidates = ["輝", "ヒカリ"] });
        Assert.Contains("1 回目、変換の前は「ひかり」", error);
        Assert.Contains("「輝」「ヒカリ」", error);
        Assert.False(keyboard!.ImeTurned); // 止まっても、日本語入力を元に戻す
        Assert.False(File.Exists(run.Log));
    }

    [Theory]
    [InlineData(0x19, 0x08, 0x19, 0x08)] // ひらがな・ローマ字なら何も変えない
    [InlineData(0x19, 0x01, 0x19, 0x01)] // 変換の方式は、作者の設定のまま
    [InlineData(0x00, 0x08, 0x19, 0x08)] // 半角英数から
    [InlineData(0x1B, 0x08, 0x19, 0x08)] // カタカナから
    [InlineData(0x19, 0x00, 0x19, 0x08)] // 無変換では、スペースで変換できない
    public void 日本語入力をひらがなにするとき_変換の方式を無変換にしない(
        uint conversion, uint sentence, uint expected, uint expectedSentence) =>
        Assert.Equal((expected, expectedSentence), WindowsKeyboard.Hiragana(conversion, sentence));

    [Fact]
    public void 架空の10万件で_4語の件数とIDの集合が期待値と一致する()
    {
        using var area = new TestArea();
        Assert.Equal(0, area.Run("search-db", "--candidate", "avalonia").Code);
        var database = Path.Combine(area.Root, "avalonia", "search", "memos-100k.sqlite3");
        foreach (var term in new[] { "光", "構図", "食後の", "海岸" })
        {
            var ids = Path.Combine(area.Root, "ids.txt");
            File.WriteAllLines(ids, LargeSearch.Find(database, term).Select(f => f.Id.ToString()));
            var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3");
            foreach (var arg in new[] { Path.Combine(TestArea.Repository, "shared/test-data/testdata.py"),
                         "check-ids", "--term", term, "--file", ids }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
    }
}
