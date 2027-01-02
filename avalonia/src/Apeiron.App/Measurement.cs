using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Apeiron.Core;
using Avalonia;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;

namespace Apeiron.App;

/// <summary>1 回の起動で行う測定。scripts/measure.py が JSON で渡す。</summary>
internal sealed record MeasureJob
{
    /// <summary>計測ログの書き出し先。結果の概要は、同じ名前の .json に書く。</summary>
    public required string Log { get; init; }
    public string? Photos { get; init; }
    public string? Database { get; init; }

    /// <summary>起動を指示した時刻（1970 年からのミリ秒）。</summary>
    public double LaunchedMs { get; init; }
    public int Prefetch { get; init; } = EnlargedPhotos.DefaultPrefetch;

    /// <summary>拡大した写真を表示する領域の大きさ（ピクセル）。</summary>
    public int ViewWidth { get; init; } = 1280;
    public int ViewHeight { get; init; } = 856;

    /// <summary>計測ログにそのまま写す条件（commit、drive、phase など）。</summary>
    public required Dictionary<string, string> Conditions { get; init; }
    public required MeasureStep[] Steps { get; init; }
    public ExpectedHits[] Expected { get; init; } = [];
}

/// <param name="Do">B01〜B05、または準備の open（フォルダを開く）・pass（一巡）・search（4 語の検索）・extract。</param>
internal sealed record MeasureStep(string Do, string InputMode = "auto", int RepeatMs = 500,
    int InitialDelayMs = 0, string InputKind = "none", bool Loading = false, ManuscriptStep? Manuscript = null);

internal sealed record ExpectedHits(string Term, int Count, string IdsSha256);

/// <summary>測定を続けられない。この回の記録は使わない。</summary>
internal sealed class MeasureException(string message) : Exception(message);

/// <summary>
/// 性能の測定（B01〜B05）。実際の画面に、決めた間隔でキーを送り、描画が終わった時刻を記録する。
/// 写真の名前、場所、入力した文は記録しない。画面のスレッドで動き、キーだけを別のスレッドから送る。
/// </summary>
internal sealed partial class Measurement
{
    private const string Drawn = "compositor_batch_rendered";
    private static readonly string[] Columns =
    [
        "data_origin", "candidate", "commit", "build", "os", "display_scale", "view_px", "drive", "phase",
        "os_cache", "run", "scenario", "metric", "method", "end_event", "prefetch", "cache_limit", "input_mode",
        "repeat_ms", "initial_delay_ms", "input_kind", "image_loading", "planned_trials", "trial", "status",
        "started_ms", "ended_ms", "frames", "fps",
    ];

    // 「ひかりがまどにおちる」。両候補で同じ 20 打（docs/measurement-sheet.md 7 章）
    internal const string Typed = "hikarigamadoniochiru";
    internal static readonly string[] Composed =
    [
        "h", "ひ", "ひk", "ひか", "ひかr", "ひかり", "ひかりg", "ひかりが", "ひかりがm", "ひかりがま", "ひかりがまd",
        "ひかりがまど", "ひかりがまどn", "ひかりがまどに", "ひかりがまどにお", "ひかりがまどにおc", "ひかりがまどにおch",
        "ひかりがまどにおち", "ひかりがまどにおちr", "ひかりがまどにおちる",
    ];

    /// <summary>1 つの試行。時刻は、起動を指示してからのミリ秒。</summary>
    private sealed class Trial
    {
        public double? Started, Ended;
        public bool Requested; // 描画の完了を待ち始めた
        public bool Failed;
        public string Seen = ""; // B04 で、次の打鍵までに出た変換中の文字
        public string Status => Failed ? "failed" : Ended is null ? "undrawn" : "ok";
    }

    private readonly MainWindow _window;
    private readonly MeasureJob _job;
    private readonly IKeyboard _keyboard;
    private readonly double _origin;
    private readonly List<string> _rows = [];
    private string[] _columns = Columns;
    private readonly Dictionary<string, object?> _result = [];

    public Measurement(MainWindow window, MeasureJob job, IKeyboard keyboard)
    {
        (_window, _job, _keyboard) = (window, job, keyboard);
        var now = (DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds;
        _origin = Stopwatch.GetElapsedTime(0).TotalMilliseconds - Math.Max(0, now - job.LaunchedMs);
    }

    private double Now => Stopwatch.GetElapsedTime(0).TotalMilliseconds - _origin;
    private PhotoScreen Photos => _window.Photos;

    public static MeasureJob Read(string path) => JsonSerializer.Deserialize<MeasureJob>(
        File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    /// <summary>窓が開いてから呼ぶ。成功したら true。どちらの場合も結果の概要を書く。</summary>
    public async Task<bool> RunAsync()
    {
        string? error = null;
        try
        {
            await WaitAsync(() => _keyboard.IsReady, 10, "アプリの窓が手前に出ません。窓を押してから、やり直してください");
            foreach (var step in _job.Steps) await RunAsync(step);
            File.WriteAllLines(_job.Log, [string.Join(",", _columns), .. _rows]);
        }
        catch (Exception failure)
        {
            // 場所や写真の名前が混ざらないよう、知らない失敗は種類だけを書く
            error = failure is MeasureException ? failure.Message : $"測定が止まりました（{failure.GetType().Name}）";
        }
        _result["error"] = error;
        File.WriteAllText(Path.ChangeExtension(_job.Log, ".json"), JsonSerializer.Serialize(_result));
        return error is null;
    }

    private Task RunAsync(MeasureStep step) => step.Do switch
    {
        "B01" => StartAsync(step),
        "B02" => OpenAsync(step),
        "open" => OpenAsync(null),
        "B03" => SwitchAsync(step),
        "pass" => PassAsync(),
        "B04" => TypeAsync(step),
        "B05" => SearchAsync(step, 5),
        "K04" => ManuscriptAsync(step),
        "search" => SearchAsync(null, 1),
        "extract" => ExtractAsync(),
        _ => throw new MeasureException("知らない測定です"),
    };

    // ---- 描画の完了 ----

    /// <summary>
    /// 次の描画が終わったら、その時刻を渡して画面のスレッドで呼ぶ。描き始める直前に
    /// <paramref name="current"/> が false なら、別の内容に変わっているので null を渡す。
    /// 取れるのは描画の部品が画面へ渡し終えた時刻で、モニターが光るまでの時間は含まない。
    /// </summary>
    private void WhenDrawn(Func<bool> current, Action<double?> done)
    {
        var compositor = ElementComposition.GetElementVisual(_window)!.Compositor;
        compositor.RequestCompositionUpdate(() =>
        {
            if (!current())
            {
                done(null);
                return;
            }
            compositor.RequestCompositionBatchCommitAsync().Rendered.ContinueWith(_ =>
            {
                var time = Now; // 描画のスレッドで、終わった直後に取る
                Dispatcher.UIThread.Post(() => done(time));
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        });
    }

    private void End(Trial trial, Func<bool> current)
    {
        if (trial.Requested || trial.Started is null) return;
        trial.Requested = true;
        WhenDrawn(current, time =>
        {
            trial.Ended = time;
            if (time is null) trial.Requested = false; // 同じ内容に戻れば、もう一度待つ
        });
    }

    private Task<bool> DrawnAsync()
    {
        var done = new TaskCompletionSource<bool>();
        WhenDrawn(() => true, _ => done.TrySetResult(true));
        return done.Task;
    }

    private static async Task WaitAsync(Func<bool> ready, double seconds, string? message)
    {
        var limit = Stopwatch.StartNew();
        while (!ready())
        {
            if (limit.Elapsed.TotalSeconds > seconds)
            {
                if (message is not null) throw new MeasureException(message);
                return;
            }
            await Task.Delay(5);
        }
    }

    private bool AllLoaded => Photos.Thumbnails is { } all && all.Done == all.Tiles.Count;

    private Task QuietAsync() => WaitAsync(() => AllLoaded && _window.Enlarged.IsIdle, 600, "写真の読み込みが終わりません");

    // ---- キー ----

    /// <summary>決めた間隔でキーを送る。画面が忙しくても間隔は変えない。hold なら離さずに押し続ける。</summary>
    private Task SendAsync(IReadOnlyList<Key> keys, int first, int interval, bool hold, Action<int> sending) =>
        Task.Run(() =>
        {
            var clock = Stopwatch.StartNew();
            try
            {
                for (var i = 0; i < keys.Count; i++)
                {
                    var at = i == 0 ? 0 : first + (i - 1) * (double)interval;
                    while (at - clock.Elapsed.TotalMilliseconds is > 0 and var rest)
                        Thread.Sleep(TimeSpan.FromMilliseconds(rest));
                    // ほかのアプリへ打たないよう、毎回確かめる
                    if (!_keyboard.IsReady)
                        throw new MeasureException("測定中に別の窓へ切り替わったため、止めました");
                    sending(i);
                    _keyboard.Send(keys[i], down: true);
                    if (!hold) _keyboard.Send(keys[i], down: false);
                }
            }
            finally
            {
                if (hold) _keyboard.Send(keys[0], down: false);
            }
        });

    private Task PressAsync(Key key) => SendAsync([key], 0, 0, hold: false, _ => { });

    // ---- B01・B02 ----

    private async Task StartAsync(MeasureStep step)
    {
        Trial response = new() { Started = 0 }, ready = new() { Started = 0 };
        void Selected() => End(response, () => true);
        Photos.SelectionChanged += Selected;
        await PressAsync(Key.Right); // 最初の操作。一覧の選択が 1 つ進む
        await WaitAsync(() => response.Ended is not null, 30, null);
        Photos.SelectionChanged -= Selected;
        // 索引は窓を出す前に作り終えている。残りの、最初の一覧の画像を待つ
        await QuietAsync();
        End(ready, () => true);
        await WaitAsync(() => ready.Ended is not null, 30, null);
        Write(step, "first_response", Drawn, [response], view: false);
        Write(step, "init_done", "index_and_first_list_rendered", [ready], view: false);
    }

    private async Task OpenAsync(MeasureStep? step)
    {
        if (_job.Photos is not { } folder) throw new MeasureException("写真のフォルダが指定されていません");
        await FitViewAsync();
        Trial first = new(), operable = new(), all = new();
        void Check()
        {
            if (_window.Enlarged.Current.Image is not null || Photos.Thumbnails!.Tiles.Any(t => t.Image is not null))
                End(first, () => true);
            if (AllLoaded) End(all, () => true);
        }
        _window.PickFolder = () =>
        {
            first.Started = operable.Started = all.Started = Now;
            return Task.FromResult<string?>(folder);
        };
        _window.Enlarged.Changed += Check;
        Photos.Progressed += Check;
        try
        {
            // 開けなかったときは前の写真が残るので、その写真を測らないように確かめる
            if (await _window.OpenPhotosAsync() is { } reason)
                throw new MeasureException($"写真のフォルダを開けません。{reason}");
            if (_window.PhotoCount == 0) throw new MeasureException("写真のフォルダの直下に RAW（.arw）がありません");
            if (!_window.ShowsPhotosOf(folder)) throw new MeasureException("指定したフォルダと違う写真が出ています");
            // 一覧が描かれ、次の入力を受け取れるようになった時点
            await DrawnAsync();
            await Dispatcher.UIThread.InvokeAsync(() => operable.Ended = Now, DispatcherPriority.Input);
            await QuietAsync();
            Check();
            await WaitAsync(() => first.Ended is not null && all.Ended is not null, 30, null);
        }
        finally
        {
            _window.Enlarged.Changed -= Check;
            Photos.Progressed -= Check;
        }
        _result["photos"] = _window.PhotoCount;
        if (step is null) return;
        Write(step, "first_photo", Drawn, [first]);
        Write(step, "operable", "list_rendered_and_input_ready", [operable]);
        Write(step, "all_loaded", Drawn, [all]);
    }

    /// <summary>広げた写真の領域が、決めた大きさになるように窓を変える。</summary>
    private async Task FitViewAsync()
    {
        if (!_window.ShowsPhotos) await _window.ShowScreenAsync(photos: true);
        Photos.Widen(true);
        for (var i = 0; i < 3; i++)
        {
            await DrawnAsync();
            var (width, height) = ViewSize();
            if ((width, height) == (_job.ViewWidth, _job.ViewHeight)) break;
            _window.Width = _window.ClientSize.Width + (_job.ViewWidth - width) / _window.RenderScaling;
            _window.Height = _window.ClientSize.Height + (_job.ViewHeight - height) / _window.RenderScaling;
            await Task.Delay(200);
        }
        _result["view"] = $"{ViewSize().Width}x{ViewSize().Height}";
        Photos.Widen(false);
        await DrawnAsync();
    }

    private (int Width, int Height) ViewSize() =>
        ((int)Math.Round(Photos.View.Bounds.Width * _window.RenderScaling),
            (int)Math.Round(Photos.View.Bounds.Height * _window.RenderScaling));

    // ---- B03 ----

    private async Task SwitchAsync(MeasureStep step)
    {
        await ShowFirstAsync();
        var trials = Trials(_window.PhotoCount - 1);
        var at = 0; // 最後に受け取ったキーの番号。その写真が、一覧の同じ番号にある
        void Received(Key key)
        {
            if (key == Key.Right && at < trials.Length) trials[at++].Started = Now;
        }
        void Changed()
        {
            if (at == 0 || Photos.Tiles.SelectedIndex != at) return;
            var (trial, index) = (trials[at - 1], at);
            var state = _window.Enlarged.Current;
            if (state.Error is not null) trial.Failed = true;
            else if (state.Image is not null) End(trial, () => at == index); // 次へ移っていれば描かれない
        }
        _window.KeyReceived += Received;
        _window.Enlarged.Changed += Changed;
        var hold = step.InputMode == "hold";
        await SendAsync(Enumerable.Repeat(Key.Right, trials.Length).ToArray(),
            hold ? step.InitialDelayMs : step.RepeatMs, step.RepeatMs, hold, _ => { });
        await WaitAsync(() => at == trials.Length && (trials[^1].Failed || trials[^1].Ended is not null), 30, null);
        _window.KeyReceived -= Received;
        _window.Enlarged.Changed -= Changed;
        // 受け取れなかったキーは未描画と区別できないので、この回を使わない
        if (at != trials.Length) throw new MeasureException("送ったキーの一部が届きませんでした");
        Write(step, "photo_drawn", Drawn, trials, loading: true);
    }

    private async Task ShowFirstAsync()
    {
        if (!_window.ShowsPhotos) await _window.ShowScreenAsync(photos: true);
        if (_window.PhotoCount < 2) throw new MeasureException("写真が 2 枚以上必要です");
        Photos.Tiles.SelectedIndex = 0;
        Photos.Tiles.ScrollIntoView(0);
        Photos.Widen(true);
        await QuietAsync();
        await DrawnAsync();
    }

    /// <summary>再表示の準備。全部の写真を 1 枚ずつ拡大して表示する。</summary>
    private async Task PassAsync()
    {
        await ShowFirstAsync();
        for (var i = 0; i < _window.PhotoCount; i++)
        {
            Photos.Tiles.SelectedIndex = i;
            await WaitAsync(() => _window.Enlarged.Current is { Image: not null } or { Error: not null }, 60,
                "写真の読み込みが終わりません");
            await DrawnAsync();
        }
        await QuietAsync();
    }

    // ---- B04 ----

    private async Task TypeAsync(MeasureStep step)
    {
        await _window.ShowScreenAsync(photos: false);
        await QuietAsync();
        var editor = _window.Editor;
        _window.OpenForTyping();
        await DrawnAsync();
        var presenter = editor.GetVisualDescendants().OfType<TextPresenter>().Single();
        string Preedit() => HalfWidth(presenter.PreeditText ?? "");
        using var stop = new CancellationTokenSource();
        var loads = 0;
        var loading = !step.Loading ? Task.CompletedTask : Task.Run(() =>
        {
            for (var i = 0; !stop.IsCancellationRequested; i++)
            {
                _window.LoadUnseen(i);
                Interlocked.Increment(ref loads);
            }
        });
        Trial[] trials;
        try
        {
            await PrepareImeAsync(Preedit);
            if (step.Loading) await WaitAsync(() => loads > 0, 30, "写真を読み込めません");
            editor.Text = "";
            trials = step.InputKind == "committed"
                ? await CommitAsync(step, presenter, Preedit)
                : await ComposeAsync(step, presenter, Preedit);
        }
        finally
        {
            await stop.CancelAsync();
            await loading;
            if (!_keyboard.RestoreIme())
                _result["ime_notice"] = "日本語入力の設定を、測定の前と同じに戻せませんでした。ATOK の設定を確かめてください";
            _window.OpenForTyping(); // 打った文を捨て、保存済みの内容に戻す
        }
        if (step.Loading) _result[$"background_loads_{step.InputKind}"] = loads;
        Write(step, "text_drawn", Drawn, trials, view: false, loading: step.Loading);
    }

    /// <summary>
    /// 変換中の全角の英字（「ひｋ」など）を、比べるために半角の小文字にする。
    /// string.Normalize は、ICU を使わない設定（InvariantGlobalization）では全角を半角にしない。
    /// </summary>
    internal static string HalfWidth(string text) => string.Concat(text.Select(
        c => c is >= '\uFF01' and <= '\uFF5E' ? (char)(c - 0xFEE0) : c)).ToLowerInvariant();

    private async Task<Trial[]> ComposeAsync(MeasureStep step, TextPresenter presenter, Func<string> preedit)
    {
        var trials = await TypeReadingAsync(step, presenter, preedit);
        await PressAsync(Key.Enter);
        // 変換中の表示が消えてから、確定した文字が入ることがある。両方を待ってから捨てる
        await WaitAsync(() => preedit() == "" && _window.Editor.Text != "", 5, "変換を終えられません");
        return trials;
    }

    /// <summary>「ひかりがまどにおちる」を 20 打で打ち、1 打ごとの描画を待つ。変換中のまま返る。</summary>
    private async Task<Trial[]> TypeReadingAsync(MeasureStep step, TextPresenter presenter, Func<string> preedit)
    {
        var trials = Trials(Typed.Length);
        var sent = -1;
        void Changed(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != TextPresenter.PreeditTextProperty || preedit() is not { Length: > 0 } text) return;
            trials[Math.Max(0, Volatile.Read(ref sent))].Seen = text;
            var at = Array.IndexOf(Composed, text);
            // 送っていない内容が出たら、IME が別の読み方をしている
            if (at < 0 || at > Volatile.Read(ref sent)) trials[Math.Max(0, Volatile.Read(ref sent))].Failed = true;
            else End(trials[at], () => preedit() == text);
        }
        presenter.PropertyChanged += Changed;
        try
        {
            // IME はアプリより先にキーを受け取るので、送る直前の時刻を始まりとする
            await SendAsync(Typed.Select(c => Key.A + (c - 'a')).ToArray(), step.RepeatMs, step.RepeatMs, hold: false, i =>
            {
                trials[i].Started = Now;
                Volatile.Write(ref sent, i);
            });
            // 画面の処理が打鍵より遅れていれば、最後の文字が届くまで待つ。時刻の記録には影響しない
            await WaitAsync(() => preedit() == Composed[^1] || trials.Any(t => t.Failed), 30, null);
            await WaitAsync(() => trials[^1].Status != "undrawn", 5, null);
        }
        finally
        {
            presenter.PropertyChanged -= Changed;
        }
        // 試し（measure.py の check）で、どこが違ったかを画面に出すためのもの。計測ログには入れない
        if (trials.Any(t => t.Status != "ok"))
            _result["typing_problem"] = string.Concat(trials.Index().Where(t => t.Item.Status != "ok").Select(
                t => $"{t.Index + 1} 打目 {t.Item.Status}「{t.Item.Seen}」"));
        return trials;
    }

    private async Task<Trial[]> CommitAsync(MeasureStep step, TextPresenter presenter, Func<string> preedit)
    {
        var trials = Trials(20);
        var at = 0;
        void Changed(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            var text = new string('光', at + 1);
            bool Committed() => _window.Editor.Text == text && presenter.Text == text && preedit() == "";
            if (Committed()) End(trials[at], Committed);
        }
        presenter.PropertyChanged += Changed;
        var pause = TimeSpan.FromMilliseconds(step.RepeatMs);
        for (; at < trials.Length; at++)
        {
            await SendAsync("hikari".Select(c => Key.A + (c - 'a')).ToArray(), step.RepeatMs, step.RepeatMs,
                hold: false, _ => { });
            await WaitAsync(() => preedit() == "ひかり", 3, null);
            await Task.Delay(pause);
            // 変換の候補の順は辞書の学習で変わる。「光」が出るまで候補を送る
            var seen = new List<string> { preedit() };
            for (var i = 0; i < 30 && preedit() != "光"; i++)
            {
                var before = preedit();
                await PressAsync(Key.Space);
                // 変換が間に合わないうちに次を送ると、「光」を通り過ぎてしまう
                await WaitAsync(() => preedit() != before, 1, null);
                await Task.Delay(pause);
                seen.Add(preedit());
            }
            if (preedit() != "光") throw new MeasureException(Describe(at + 1, seen));
            var trial = trials[at];
            await SendAsync([Key.Enter], 0, 0, hold: false, _ => trial.Started = Now);
            await WaitAsync(() => trial.Ended is not null, 5, null);
            await Task.Delay(pause);
            if (_window.Editor.Text != new string('光', at + 1)) throw new MeasureException("確定した文字が違います");
        }
        presenter.PropertyChanged -= Changed;
        return trials;
    }

    /// <summary>
    /// 変換できなかったときに、どこで止まったかを伝える文。測定用の「ひかり」から出た候補だけを含み、
    /// 画面に出すだけで、計測ログには書かない。
    /// </summary>
    internal static string Describe(int trial, IReadOnlyList<string> seen)
    {
        static string Quote(string text) => text == "" ? "（空）" : $"「{text}」";
        var shown = new List<string>();
        foreach (var text in seen.Skip(1))
            if (shown.Count == 0 || shown[^1] != Quote(text)) shown.Add(Quote(text));
        return $"「ひかり」を「光」に変換できませんでした。{trial} 回目、変換の前は{Quote(seen[0])}、"
            + $"スペースを {seen.Count - 1} 回送る間の表示は{string.Concat(shown.Take(12))}";
    }

    /// <summary>「あ」と打てるまで待つ。日本語入力を自動でオンにできなければ、作者に頼む。</summary>
    private async Task PrepareImeAsync(Func<string> preedit)
    {
        for (var i = 0; i < 20; i++)
        {
            _window.Editor.Focus();
            if (!_keyboard.TurnOnIme())
            {
                const string notice = "日本語入力の設定を読み取れないため、自動では変えません";
                _result["ime_notice"] = notice;
                _window.ShowNotice($"{notice}。ひらがな・ローマ字入力にしてください");
            }
            await Task.Delay(200);
            await PressAsync(Key.A);
            await WaitAsync(() => preedit() != "", 1, null);
            var ready = preedit() == "あ";
            for (var n = 0; n < 5 && preedit() != ""; n++)
            {
                await PressAsync(Key.Escape);
                await WaitAsync(() => preedit() == "", 1, null);
            }
            _window.Editor.Text = "";
            if (ready) return;
            _window.ShowNotice("測定を待っています。日本語入力をオン（ひらがな・ローマ字入力）にしてください");
            await Task.Delay(2000);
        }
        throw new MeasureException("日本語入力で「あ」と打てませんでした");
    }

    // ---- B05 ----

    /// <param name="step">null なら再表示の準備で、記録しない。</param>
    private async Task SearchAsync(MeasureStep? step, int times)
    {
        if (_job.Database is not { } database || _job.Expected.Length == 0)
            throw new MeasureException("検索用のデータが指定されていません");
        await _window.ShowScreenAsync(photos: false);
        await DrawnAsync();
        List<Trial> queries = [], results = [];
        foreach (var expected in _job.Expected)
        {
            for (var i = 0; i < times; i++)
            {
                Trial query = new() { Started = Now }, result = new() { Started = Now };
                var found = LargeSearch.Find(database, expected.Term);
                query.Ended = Now;
                _window.ShowFound(expected.Term, found.Select(
                    f => new Entry($"記録 {f.Id}", f.Body, null, null)).ToList());
                End(result, () => true);
                await WaitAsync(() => result.Ended is not null, 30, null);
                // 照合は時間に入れない
                query.Failed = result.Failed = found.Count != expected.Count
                    || LargeSearch.Hash(found.Select(f => f.Id)) != expected.IdsSha256;
                queries.Add(query);
                results.Add(result);
                await Task.Delay(100);
            }
        }
        _window.Search(null);
        _result["sqlite"] = LargeSearch.SqliteVersion();
        _result["database_bytes"] = new FileInfo(database).Length;
        _result["search_correct"] = !queries.Any(q => q.Failed);
        if (step is null) return;
        Write(step, "query_done", "query_returned", queries, view: false);
        Write(step, "result_drawn", Drawn, results, view: false);
    }

    // ---- 取り出した JPEG の一覧 ----

    /// <summary>両候補の照合（compare_extracts.py）に使う一覧。写真の名前は書かない。</summary>
    private async Task ExtractAsync()
    {
        var lines = new List<string> { "index,status,width,height,sha256" };
        for (var i = 0; i < _window.PhotoCount; i++)
        {
            var (index, data) = (i, (byte[]?)null);
            try { data = await Task.Run(() => _window.ReadJpeg(index)); }
            catch (Exception error) when (PhotoLoader.IsReadFailure(error)) { }
            using var codec = data is null ? null : SKCodec.Create(new MemoryStream(data));
            lines.Add(codec is null ? $"{i + 1},missing,,,"
                : $"{i + 1},ok,{codec.Info.Width},{codec.Info.Height},{Convert.ToHexStringLower(SHA256.HashData(data!))}");
        }
        File.WriteAllLines(Path.ChangeExtension(_job.Log, ".extract.csv"), lines);
    }

    // ---- 計測ログ ----

    private static Trial[] Trials(int count) => Enumerable.Range(0, count).Select(_ => new Trial()).ToArray();

    private void Write(MeasureStep step, string metric, string end, IReadOnlyList<Trial> trials,
        bool view = true, bool loading = false)
    {
        var typed = step.Do is "B03" or "B04";
        var (width, height) = ViewSize();
        for (var i = 0; i < trials.Count; i++)
        {
            var trial = trials[i];
            var values = new Dictionary<string, string>(_job.Conditions)
            {
                ["candidate"] = "avalonia",
                ["display_scale"] = Math.Round(_window.RenderScaling * 100).ToString(CultureInfo.InvariantCulture),
                ["view_px"] = view ? $"{width}x{height}" : "none",
                ["scenario"] = step.Do,
                ["metric"] = metric,
                ["method"] = "internal",
                ["end_event"] = end,
                ["prefetch"] = _job.Prefetch.ToString(CultureInfo.InvariantCulture),
                ["cache_limit"] = EnlargedPhotos.Limit.ToString(CultureInfo.InvariantCulture),
                ["input_mode"] = typed ? step.InputMode : "none",
                ["repeat_ms"] = typed ? step.RepeatMs.ToString(CultureInfo.InvariantCulture) : "none",
                ["initial_delay_ms"] = typed && step.InputMode == "hold"
                    ? step.InitialDelayMs.ToString(CultureInfo.InvariantCulture) : "none",
                ["input_kind"] = step.InputKind,
                ["image_loading"] = loading || step.Do is "B01" or "B02" ? "yes" : "no",
                ["planned_trials"] = trials.Count.ToString(CultureInfo.InvariantCulture),
                ["trial"] = (i + 1).ToString(CultureInfo.InvariantCulture),
                ["status"] = trial.Status,
                ["started_ms"] = Milliseconds(trial.Started),
                ["ended_ms"] = trial.Status == "ok" ? Milliseconds(trial.Ended) : "",
                ["frames"] = "", ["fps"] = "",
            };
            _rows.Add(string.Join(",", Columns.Select(c => values[c])));
        }
    }

    private static string Milliseconds(double? value) => value?.ToString("0.000", CultureInfo.InvariantCulture) ?? "";
}
