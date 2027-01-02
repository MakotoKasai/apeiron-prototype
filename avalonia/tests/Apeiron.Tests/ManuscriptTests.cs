using System.Diagnostics;
using System.Text.Json;
using Apeiron.App;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;

namespace Apeiron.Tests;

/// <summary>K04 の 1 試行が、決めた操作列のとおりに進み、共通の照合と集計が受け取れること。時間の値は使わない。</summary>
public class ManuscriptTests
{
    private sealed class Run : IDisposable
    {
        public TestArea Area { get; } = TestArea.ForK();
        public string Log => Path.Combine(Path.GetDirectoryName(Area.Root)!, Path.GetFileName(Area.Root) + ".csv");
        public JsonElement Result { get; private set; }
        public string[][] Rows => File.ReadAllLines(Log).Skip(1).Select(l => l.Split(',')).ToArray();

        /// <summary>失敗したときに、止まった理由と 1 打ごとの結果を出す。</summary>
        public string Detail => $"{Result}\n{string.Join("\n", Rows.Select(r => string.Join(",", r[Stage..])))}";

        public async Task<string?> GoAsync(string kind, string position, int interval,
            Func<MainWindow, MeasurementTests.FakeKeyboard> keyboard, Action<string>? afterSave = null, bool missing = false)
        {
            var input = JsonDocument.Parse(File.ReadAllText(Path.Combine(TestArea.Repository,
                "shared/test-data/samples/k04-input.json"))).RootElement.GetProperty("manuscripts").EnumerateArray()
                .Single(m => m.GetProperty("manuscript").GetString() == kind);
            var place = input.GetProperty("positions").EnumerateArray()
                .Single(p => p.GetProperty("position").GetString() == position);
            var job = new MeasureJob
            {
                Log = Log, LaunchedMs = (DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds,
                Steps =
                [
                    new MeasureStep("K04", RepeatMs: interval, Manuscript: new ManuscriptStep(
                        input.GetProperty("file").GetString()!, kind, position, place.GetProperty("offset").GetInt32(),
                        place.GetProperty("before").GetString()!, place.GetProperty("after").GetString()!, 1, "initial")),
                ],
                Conditions = new()
                {
                    ["data_origin"] = "synthetic", ["commit"] = "0000000", ["build"] = "release",
                    ["os"] = "Linux 0", ["ime"] = "Fake IME 1",
                },
            };
            var note = Path.Combine(Area.WorkspaceFolder, "notes", input.GetProperty("file").GetString()!);
            // missing なら、保存の直後に一覧を読み直すときに、原稿が見つからない
            var window = new MainWindow
            {
                SaveCheckpoint = point => { if (missing && point == Core.SavePoint.Replaced) File.Delete(note); },
            };
            window.OpenWorkspace(Area.WorkspaceFolder);
            window.Show();
            var run = new Measurement(window, job, keyboard(window)) 
            {
                ConvertSeconds = 0.5,
                BeforeReopen = () => afterSave?.Invoke(note),
            }.RunAsync();
            var limit = Stopwatch.StartNew();
            while (!run.IsCompleted)
            {
                Assert.True(limit.Elapsed.TotalSeconds < 120, "測定が終わらない");
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(2);
            }
            window.Close(); // 未保存が残れば閉じない
            Assert.False(window.IsVisible);
            Result = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(Log, ".json"))).RootElement;
            return Result.GetProperty("error").GetString();
        }

        public void Dispose()
        {
            File.Delete(Log);
            File.Delete(Path.ChangeExtension(Log, ".json"));
            Area.Dispose();
        }
    }

    private const int Stage = 14, Op = 15, Status = 16, Reason = 17, Response = 18;

    [AvaloniaTheory]
    [InlineData("short", "head")]
    [InlineData("short", "middle")]
    [InlineData("long", "middle")]
    [InlineData("long", "end")]
    public async Task 決めた位置に1回だけ入れて保存し_41打の応答を残す(string kind, string position)
    {
        using var run = new Run();
        Assert.Null(await run.GoAsync(kind, position, 120,
            window => new(window) { Candidates = ["光が窓に落ちる"] }));
        Assert.False(run.Result.TryGetProperty("stopped", out _), run.Detail);
        Assert.True(run.Result.GetProperty("opened").GetBoolean());
        Assert.True(run.Result.GetProperty("reopened").GetBoolean());
        Assert.Equal(1, run.Result.GetProperty("escape_presses").GetInt32());
        var rows = run.Rows;
        Assert.Equal(Enumerable.Range(1, 41).Select(i => $"{i}"), rows.Select(r => r[Op]));
        Assert.Equal(40, rows.Count(r => r[Stage] == "composing"));
        Assert.All(rows, r => Assert.Equal(r[Status] == "ok", r[Response] != ""));
        // 画面のない環境の速さに左右されないよう、遅れのほかの欠測がないことを確かめる
        Assert.True(rows.All(r => r[Reason] is "none" or "not_drawn") && rows[^1][Status] == "ok", run.Detail);
        Assert.DoesNotContain("光", File.ReadAllText(run.Log));

        var (code, output) = run.Area.Run("k-verify", "--candidate", "avalonia", "--state", $"k04-{kind}-{position}");
        Assert.True(code == 0, output);
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3")
            { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { Path.Combine(TestArea.Repository, "benchmarks/k04_summarize.py"), run.Log })
            start.ArgumentList.Add(arg);
        using var summary = Process.Start(start)!;
        var error = summary.StandardError.ReadToEndAsync();
        await summary.StandardOutput.ReadToEndAsync();
        await summary.WaitForExitAsync();
        Assert.True(summary.ExitCode == 0, await error);
    }

    [AvaloniaFact]
    public async Task 画面の処理が打鍵より遅れても_最後の文字まで待ってから進む()
    {
        using var run = new Run();
        Assert.Null(await run.GoAsync("short", "end", 10,
            window => new(window) { Candidates = ["光が窓に落ちる"], BusyMs = 280 }));
        Assert.False(run.Result.TryGetProperty("stopped", out _), run.Detail);
        Assert.Equal(0, run.Area.Run("k-verify", "--candidate", "avalonia", "--state", "k04-short-end").Code);
    }

    [AvaloniaTheory]
    [InlineData("消えた", false)]
    [InlineData("変わった", true)]
    [InlineData("一覧にない", false)]
    public async Task 保存した後に開き直せないか中身が違えば_一致と記録しない(string what, bool opened)
    {
        using var run = new Run();
        Assert.Null(await run.GoAsync("short", "middle", 10, window => new(window) { Candidates = ["光が窓に落ちる"] },
            note =>
            {
                if (what == "消えた") File.Delete(note);
                else if (what == "変わった") File.AppendAllText(note, "別の内容");
            }, missing: what == "一覧にない"));
        Assert.True(run.Result.GetProperty("saved").GetBoolean(), run.Detail);
        Assert.Equal(opened, run.Result.GetProperty("opened").GetBoolean());
        Assert.False(run.Result.GetProperty("reopened").GetBoolean());
    }

    [AvaloniaFact]
    public async Task 変換できないか_途中で窓が切り替われば_保存せずに欠測として残す()
    {
        using var run = new Run();
        Assert.Null(await run.GoAsync("short", "middle", 10, window => new(window) { Candidates = ["光が間戸に落ちる"] }));
        Assert.Contains("変換できません", run.Result.GetProperty("stopped").GetString());
        Assert.All(run.Rows.Skip(20), r => Assert.Equal(("missing", "aborted"), (r[Status], r[Reason])));
        Assert.Equal(0, run.Area.Run("k-verify", "--candidate", "avalonia").Code);

        var sent = 0;
        Assert.Null(await run.GoAsync("short", "middle", 10, window =>
        {
            var keyboard = new MeasurementTests.FakeKeyboard(window) { Candidates = ["光が窓に落ちる"] };
            keyboard.Sending = () => { if (++sent == 12) keyboard.IsReady = false; };
            return keyboard;
        }));
        Assert.All(run.Rows, r => Assert.Equal("interrupted", r[Reason]));
        Assert.Equal(0, run.Area.Run("k-verify", "--candidate", "avalonia").Code);
    }
}
