using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Apeiron.App;

/// <summary>K04 の 1 試行。値は共通の samples/k04-input.json と試行の番号から measure.py が作る。</summary>
/// <param name="File">notes/ の中の原稿。</param>
/// <param name="Offset">挿入する場所。改行も 1 と数えた文字数。</param>
/// <param name="Measurement">initial（初回）か retest-1（再測定）。</param>
internal sealed record ManuscriptStep(string File, string Kind, string Position, int Offset, string Before,
    string After, int Trial, string Measurement);

/// <summary>K04。短文か長文の決めた位置で、変換・取り消し・確定・保存をする（shared/scenarios/knowledge-work.md）。</summary>
internal sealed partial class Measurement
{
    private const string Sentence = "光が窓に落ちる";
    private static readonly string[] ManuscriptColumns =
    [
        "data_origin", "candidate", "commit", "build", "os", "ime", "display_scale", "interval_ms", "start_event",
        "end_event", "manuscript", "position", "trial", "measurement", "stage", "op", "status", "reason", "response_ms",
    ];

    private async Task ManuscriptAsync(MeasureStep step)
    {
        var manuscript = step.Manuscript ?? throw new MeasureException("原稿が指定されていません");
        await _window.ShowScreenAsync(photos: false);
        await QuietAsync();
        var editor = _window.Editor;
        _window.OpenForTyping(); // 日本語入力の準備は、原稿ではなく架空のメモの上で行い、捨てる
        await DrawnAsync();
        var presenter = editor.GetVisualDescendants().OfType<TextPresenter>().Single();
        string Preedit() => HalfWidth(presenter.PreeditText ?? "");
        var trials = Trials(2 * Typed.Length + 1);
        string? reason = null;
        try
        {
            await PrepareImeAsync(Preedit);
            if (!_window.OpenNote(manuscript.File)) throw new MeasureException("K04 の原稿を開けません");
            var before = editor.Text ?? "";
            if (!before.AsSpan(0, Math.Min(manuscript.Offset, before.Length)).EndsWith(manuscript.Before)
                || !before.AsSpan(Math.Min(manuscript.Offset, before.Length)).StartsWith(manuscript.After))
                throw new MeasureException("K04 の原稿が、最初の内容ではありません");
            try
            {
                await ManuscriptAsync(step, manuscript, presenter, Preedit, before, trials);
            }
            catch (MeasureException failure)
            {
                // 途中で止まった試行も、欠測として残す。保存はしないので、原稿は変わらない
                reason = _keyboard.IsReady ? "aborted" : "interrupted";
                _result["stopped"] = failure.Message;
                for (var i = 0; i < 5 && Preedit() != "" && _keyboard.IsReady; i++)
                {
                    await PressAsync(Key.Escape);
                    await Task.Delay(200);
                }
            }
        }
        finally
        {
            if (!_keyboard.RestoreIme())
                _result["ime_notice"] = "日本語入力の設定を、測定の前と同じに戻せませんでした。ATOK の設定を確かめてください";
            _window.OpenForTyping();
        }
        WriteManuscript(step, manuscript, trials, reason);
    }

    private async Task ManuscriptAsync(MeasureStep step, ManuscriptStep manuscript, TextPresenter presenter,
        Func<string> preedit, string before, Trial[] trials)
    {
        var editor = _window.Editor;
        var pause = TimeSpan.FromMilliseconds(step.RepeatMs);
        var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().First();
        editor.Focus();
        editor.CaretIndex = manuscript.Offset;
        var place = scroll.Offset;
        for (var still = 0; still < 5; still++) // スクロールが止まるまで
        {
            await DrawnAsync();
            await Task.Delay(50);
            if (scroll.Offset != place) (place, still) = (scroll.Offset, -1);
        }
        var moved = 0.0;
        void Scrolled(object? sender, ScrollChangedEventArgs e) =>
            moved = Math.Max(moved, Math.Abs(scroll.Offset.Y - place.Y));
        scroll.ScrollChanged += Scrolled;
        try
        {
            await TypeAsync(0);
            await ConvertAsync(preedit, pause);
            // 左右キーの働きは日本語入力の設定で違う。文節が移ったか、文字が変わったかを残す
            var first = _window.Composition;
            await PressAsync(Key.Right);
            await Task.Delay(pause);
            _result["clause"] = preedit() != Sentence ? "text_changed"
                : first is { Length: > 0 } f && _window.Composition is { Length: > 0 } c
                    ? c.Start != f.Start ? "moved" : "not_moved" : "unknown";
            await PressAsync(Key.Left);
            await Task.Delay(pause);
            var presses = 0;
            for (; presses < 3 && preedit() != ""; presses++)
            {
                await PressAsync(Key.Escape);
                await Task.Delay(pause);
            }
            _result["escape_presses"] = presses;
            if (preedit() != "") throw new MeasureException("Esc を 3 回押しても、変換中の文字が消えません");
            if (editor.Text != before) throw new MeasureException("取り消した後の原稿が、入力の前と違います");

            await TypeAsync(Typed.Length);
            await ConvertAsync(preedit, pause);
            var expected = before.Insert(manuscript.Offset, Sentence);
            var last = trials[^1];
            bool Committed() => editor.Text == expected && presenter.Text == expected && preedit() == "";
            void Changed(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (Committed()) End(last, Committed);
            }
            presenter.PropertyChanged += Changed;
            await SendAsync([Key.Enter], 0, 0, hold: false, _ => last.Started = Now);
            await WaitAsync(() => last.Ended is not null, 5, null);
            presenter.PropertyChanged -= Changed;
            last.Failed = editor.Text != expected;
            await Task.Delay(pause);

            // 違う結果でも保存し、共通の k-verify で確かめられるようにする
            if (_window.Save() is not { Status: Core.SaveStatus.Saved }) throw new MeasureException("原稿を保存できません");
            _result["saved"] = true;
            BeforeReopen?.Invoke();
            // 開き直せなければ直前の本文が残ることがあるので、本文だけでは判断しない
            var opened = _window.OpenNote(manuscript.File);
            _result["opened"] = opened;
            _result["reopened"] = opened && editor.Text == expected;
        }
        finally
        {
            scroll.ScrollChanged -= Scrolled;
            _result["scrolled_px"] = Math.Round(moved * _window.RenderScaling);
        }

        async Task TypeAsync(int start)
        {
            var typed = await TypeReadingAsync(step, presenter, preedit);
            typed.CopyTo(trials, start);
            if (preedit() != Composed[^1]) throw new MeasureException("変換の前の文字が「ひかりがまどにおちる」になりません");
            await Task.Delay(pause);
        }
    }

    /// <summary>「光が窓に落ちる」まで変換する。自動で出せなければ、作者が選ぶのを待つ。この間は測らない。</summary>
    private async Task ConvertAsync(Func<string> preedit, TimeSpan pause)
    {
        // スペースで変わるのは最初の文節だけなので、そこが合えば止める
        for (var i = 0; i < 30 && !preedit().StartsWith("光が", StringComparison.Ordinal); i++)
        {
            var shown = preedit();
            await PressAsync(Key.Space);
            await WaitAsync(() => preedit() != shown, 1, null);
            await Task.Delay(pause);
        }
        if (preedit() != Sentence)
        {
            _window.ShowNotice("変換キーか矢印キーで「光が窓に落ちる」にしてください。Enter は押さないでください（90 秒まで待ちます）");
            _result["converted_by_hand"] = true;
            await WaitAsync(() => preedit() == Sentence, ConvertSeconds, "「光が窓に落ちる」に変換できませんでした");
            await Task.Delay(2000); // 手を離すのを待つ
            if (preedit() != Sentence) throw new MeasureException("「光が窓に落ちる」に変換できませんでした");
        }
    }

    /// <summary>手で変換してもらう時間。試験では短くする。</summary>
    internal double ConvertSeconds { get; init; } = 90;

    /// <summary>保存した後、開き直す前に呼ぶ。試験で、開き直せない場合を作る。</summary>
    internal Action? BeforeReopen { get; init; }

    private void WriteManuscript(MeasureStep step, ManuscriptStep manuscript, Trial[] trials, string? stopped)
    {
        _columns = ManuscriptColumns;
        for (var i = 0; i < trials.Length; i++)
        {
            var (trial, commit) = (trials[i], i == trials.Length - 1);
            var next = commit || i == Typed.Length - 1 ? null : trials[i + 1].Started;
            var reason = trial.Started is null ? stopped ?? "not_recorded"
                : trial.Failed ? "wrong_text"
                : trial.Ended is null ? stopped ?? "not_drawn"
                : trial.Ended > next ? "not_drawn" // 次の打鍵に間に合わなかった
                : "none";
            var values = new Dictionary<string, string>(_job.Conditions)
            {
                ["candidate"] = "avalonia",
                ["display_scale"] = Math.Round(_window.RenderScaling * 100).ToString(CultureInfo.InvariantCulture),
                ["interval_ms"] = step.RepeatMs.ToString(CultureInfo.InvariantCulture),
                ["start_event"] = "before_send_input",
                ["end_event"] = Drawn,
                ["manuscript"] = manuscript.Kind,
                ["position"] = manuscript.Position,
                ["trial"] = manuscript.Trial.ToString(CultureInfo.InvariantCulture),
                ["measurement"] = manuscript.Measurement,
                ["stage"] = commit ? "committed" : "composing",
                ["op"] = (i + 1).ToString(CultureInfo.InvariantCulture),
                ["status"] = reason == "none" ? "ok" : "missing",
                ["reason"] = reason,
                ["response_ms"] = reason == "none" ? Milliseconds(trial.Ended - trial.Started) : "",
            };
            _rows.Add(string.Join(",", ManuscriptColumns.Select(c => values[c])));
        }
    }
}
