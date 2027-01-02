import csv
import io
import json
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path

BENCHMARKS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(BENCHMARKS))

import k04_sample
import k04_summarize as k04
import summarize

PLAN = k04.read_plan(k04_sample.PLAN)
REAL_PLAN = k04.read_plan(k04.DEFAULT_PLAN.read_text(encoding="utf-8"))
LOGS = k04_sample.build_logs()
ONE = ("middle", "2")


def run(module, *argv) -> tuple[int, str, str]:
    out, err = io.StringIO(), io.StringIO()
    with redirect_stdout(out), redirect_stderr(err):
        code = module.main([str(a) for a in argv])
    return code, out.getvalue(), err.getvalue()


def measured(rows) -> list[dict[str, str]]:
    return [{**row, "data_origin": "measured"} for row in rows]


def full(measurement="initial", places=k04_sample.PLACES, values=(10.5,) * 39 + (20.25, 7)
         ) -> list[dict[str, str]]:
    """正式な計画どおり、変換中 40 打・確定時 1 打を記録した 1 候補分のログ。"""
    return [row for manuscript in k04.MANUSCRIPTS for place in places
            for row in k04_sample.trial("avalonia", manuscript, place, measurement, list(values))]


def complete(candidate="avalonia", **changed) -> list[dict[str, str]]:
    """欠測のない 1 候補分の初回ログ。"""
    return [{**row, **changed} for manuscript in k04.MANUSCRIPTS
            for n, place in enumerate(k04_sample.PLACES, 1)
            for row in k04_sample.trial(candidate, manuscript, place, "initial",
                                        [12, 48, 19, n])]


def without(rows, manuscript: str, place=ONE) -> list[dict[str, str]]:
    return [r for r in rows
            if (r["manuscript"], r["position"], r["trial"]) != (manuscript, *place)]


def replaced(initial: list, *retests: tuple[str, list]) -> list[dict[str, str]]:
    """長文・中央・2 回目だけを、指定した初回と再測定に差し替えたログ。"""
    rows = without(complete(), "long") + k04_sample.trial("avalonia", "long", ONE, "initial",
                                                         initial)
    for measurement, values in retests:
        rows += k04_sample.trial("avalonia", "long", ONE, measurement, values)
    return rows


def analyse(*logs: list[dict[str, str]], plan=PLAN):
    values = k04.trial_values(
        k04.read_logs([k04.to_csv(rows, k04.INPUT_COLUMNS) for rows in logs], plan), plan)
    return values, {(r["candidate"], r["manuscript"], r["stage"]): r
                    for r in k04.summarize(values)}


def pick(values, stage: str) -> tuple:
    found = [v for v in values if (v["manuscript"], v["position"], v["trial"], v["stage"])
             == ("long", *ONE, stage)]
    assert len(found) == 1
    return tuple(found[0][c] for c in ("value_ms", "source", "initial", "retest"))


class ValuesTest(unittest.TestCase):
    def test_maximum_of_all_keys_and_last_commit(self):
        values, summary = analyse(complete())
        self.assertEqual(len(values), 36)
        self.assertEqual(pick(values, "composing"), (48, "initial", "ok", ""))
        self.assertEqual(pick(values, "committed"), (5, "initial", "ok", ""))
        row = summary["avalonia", "long", "committed"]
        self.assertEqual([row[c] for c in ("head_ms", "middle_ms", "end_ms")],
                         ["1 2 3", "4 5 6", "7 8 9"])
        self.assertEqual([row[c] for c in ("median_ms", "max_ms", "state", "valid", "planned")],
                         ["5", "9", "complete", "9", "9"])

    def test_requested_example(self):
        rows = replaced([12, 48, 19, 16])
        values, _ = analyse(rows)
        self.assertEqual([pick(values, s)[0] for s in k04.STAGES], [48, 16])

    def test_missing_key_holds_only_its_group(self):
        for values_in, reason in (([12, None, 19, 16], "not_recorded"),
                                  ([12, "not_drawn", 19, 16], "not_drawn")):
            values, summary = analyse(replaced(values_in))
            self.assertEqual(pick(values, "composing"), (None, "pending", reason, ""))
            self.assertEqual(pick(values, "committed"), (16, "initial", "ok", ""))
            for key, row in summary.items():
                held = key == ("avalonia", "long", "composing")
                self.assertEqual(row["state"], "pending" if held else "complete", key)
                self.assertEqual(row["median_ms"] == "" and row["max_ms"] == "", held, key)
            held = summary["avalonia", "long", "composing"]
            self.assertEqual(held["middle_ms"], "48 - 48")
            self.assertEqual(held["gaps"], f"middle:2:{reason}")

    def test_retest_fills_only_the_missing_stage(self):
        initial = [12, None, 19, 16]
        values, summary = analyse(replaced(initial, ("retest-1", [10, 30, 20, 3])))
        self.assertEqual(pick(values, "composing"), (30, "retest", "not_recorded", "ok"))
        # 再測定のほうが速くても、有効だった確定時の値は差し替えない
        self.assertEqual(pick(values, "committed"), (16, "initial", "ok", "ok"))
        self.assertTrue(all(r["state"] == "complete" for r in summary.values()))
        self.assertEqual({r["valid"] for r in summary.values()}, {"9"})

    def test_second_gap_is_unmeasurable(self):
        values, summary = analyse(replaced([12, 48, 19, "interrupted"],
                                           ("retest-1", [12, 9, 9, "not_drawn"])))
        self.assertEqual(pick(values, "committed"),
                         (None, "unmeasurable", "interrupted", "not_drawn"))
        self.assertEqual(pick(values, "composing")[:2], (48, "initial"))
        row = summary["avalonia", "long", "committed"]
        self.assertEqual([row[c] for c in ("valid", "median_ms", "max_ms", "state", "gaps")],
                         ["8", "", "", "unmeasurable", "middle:2:interrupted>not_drawn"])
        others = [r for k, r in summary.items() if k != ("avalonia", "long", "committed")]
        self.assertTrue(all(r["state"] == "complete" and r["median_ms"] for r in others))

    def test_parts_of_two_measurements_are_not_combined(self):
        values, _ = analyse(replaced([12, None, 19, 16], ("retest-1", [None, 48, 19, 16])))
        self.assertEqual(pick(values, "composing")[:2], (None, "unmeasurable"))

    def test_wholly_lost_trial_needs_a_reason_row(self):
        lost = without(complete(), "long")
        again = k04_sample.trial("avalonia", "long", ONE, "retest-1", [12, 48, 19, 16])
        with self.assertRaisesRegex(k04.LogError, "初回の記録がありません"):
            analyse(lost, again)
        note = k04_sample.trial("avalonia", "long", ONE, "initial",
                                ["not_recorded", None, None, None])
        values, summary = analyse(lost, note, again)
        self.assertEqual([pick(values, s)[1] for s in k04.STAGES], ["retest", "retest"])
        self.assertTrue(all(r["state"] == "complete" for r in summary.values()))

    def test_real_plan(self):
        rows = full()
        values, summary = analyse(rows, plan=REAL_PLAN)
        self.assertEqual((len(rows), len(values)), (18 * 41, 36))
        self.assertEqual({r["max_ms"] for r in summary.values()}, {"20.25", "7"})
        # 計画の打鍵数と、共通データの操作列が同じ
        steps = json.loads((BENCHMARKS.parent / "shared/test-data/samples/k04-input.json")
                           .read_text(encoding="utf-8"))["steps"]
        for stage in k04.STAGES:
            ops = [n for s in steps if s["stage"] == stage
                   for n in range(s["ops"][0], s["ops"][1] + 1)]
            for planned in REAL_PLAN.values():
                self.assertEqual(ops, list(k04._ops(planned, stage)))
                self.assertEqual(planned["trials"], 3)


class RejectTest(unittest.TestCase):
    def assert_rejected(self, text: str, *logs):
        with self.assertRaisesRegex(k04.LogError, text):
            analyse(*logs)

    def test_retest_limits(self):
        gap, good = [12, None, 19, 16], [12, 48, 19, 16]
        self.assert_rejected("1 回まで", replaced(gap, ("retest-1", gap), ("retest-2", good)))
        self.assert_rejected("1 回まで", replaced(gap, ("retest-2", good)))
        self.assert_rejected("重複", replaced(gap, ("retest-1", gap), ("retest-1", good)))
        self.assert_rejected("欠測のない試行", replaced(good, ("retest-1", [1, 1, 1, 1])))

    def test_duplicates_within_and_across_logs(self):
        rows = complete()
        self.assert_rejected("重複", rows + rows[:1])
        self.assert_rejected("2 番目のログ.*重複", rows, rows[:1])

    def test_mixed_conditions(self):
        rows = complete()
        for column, value in (("commit", "1111111"), ("build", "debug"), ("ime", "Other IME 2"),
                              ("os", "Windows 11 26H2"), ("display_scale", "125"),
                              ("interval_ms", "400"), ("start_event", "other"),
                              ("end_event", "other")):
            with self.subTest(column=column):
                self.assert_rejected(f"混ざっています: {column}",
                                     rows[:-1] + [{**rows[-1], column: value}])
                other = complete("tauri", **{column: value})
                if column in k04.SHARED:
                    self.assert_rejected(f"混ざっています: {column}", rows, other)
                else:
                    self.assertEqual(len(analyse(rows, other)[0]), 72)

    def test_synthetic_and_measured_do_not_mix(self):
        rows = full()
        with self.assertRaisesRegex(k04.LogError, "混ざっています: data_origin"):
            analyse(rows[:-1] + measured(rows[-1:]), plan=REAL_PLAN)

    def test_measured_log_needs_the_official_plan(self):
        def plan(trials=3, composing=40, committed=1, only=""):
            return k04.read_plan("manuscript,position,trials,composing_ops,committed_ops\n" + "".join(
                f"{m},{p},3,40,1\n" if only and only != f"{m},{p}"
                else f"{m},{p},{trials},{composing},{committed}\n"
                for m in k04.MANUSCRIPTS for p in k04.POSITIONS))

        once = [p for p in k04_sample.PLACES if p[1] == "1"]
        for name, short, rows in (
                ("試行数と打鍵数", plan(1, 3), full(places=once, values=(12, 48, 19, 16))),
                ("試行数だけ", plan(1), full(places=once)),
                ("変換中の打鍵数だけ", plan(3, 3), full(values=(12, 48, 19, 16))),
                ("確定時の打鍵数だけ", plan(3, 40, 2), [
                    {**r, "stage": "committed"} if r["op"] == "41" else r
                    for r in full(values=(10,) * 42)]),
                ("1 か所だけ", plan(4, only="long,end"), full())):
            with self.subTest(name=name):
                self.assertEqual(len(analyse(rows, plan=short)[1]), 4)  # 架空なら使える
                with self.assertRaisesRegex(k04.LogError, "実測.*正式な測定計画"):
                    analyse(measured(rows), plan=short)

    def test_measured_log_with_the_official_plan(self):
        self.assertEqual(REAL_PLAN, k04.OFFICIAL_PLAN)
        rows = measured(full())
        self.assertEqual({r["state"] for r in analyse(rows, plan=REAL_PLAN)[1].values()},
                         {"complete"})
        gap = measured(k04_sample.trial("avalonia", "long", ONE, "initial",
                                        [10] * 20 + ["not_drawn"] + [10] * 19 + [7]))
        again = measured(k04_sample.trial("avalonia", "long", ONE, "retest-1", [30] * 40 + [3]))
        values, summary = analyse(without(rows, "long") + gap, plan=REAL_PLAN)
        self.assertEqual(summary["avalonia", "long", "composing"]["state"], "pending")
        values, summary = analyse(without(rows, "long") + gap, again, plan=REAL_PLAN)
        self.assertEqual([pick(values, s)[:2] for s in k04.STAGES], [(30, "retest"), (7, "initial")])
        self.assertEqual({r["state"] for r in summary.values()}, {"complete"})
        values, summary = analyse(without(rows, "long") + gap, again[1:], plan=REAL_PLAN)
        self.assertEqual(summary["avalonia", "long", "composing"]["state"], "unmeasurable")

    def test_invalid_values(self):
        rows = complete()
        for changes, text in (
                ({"response_ms": "0"}, "0 より大きい"), ({"response_ms": "-1"}, "0 より大きい"),
                ({"response_ms": "NaN"}, "0 より大きい"), ({"response_ms": ""}, "0 より大きい"),
                ({"reason": "not_drawn"}, "none"), ({"status": "missing"}, "欠測では"),
                ({"status": "missing", "reason": "not_drawn"}, "欠測では"),
                ({"status": "missing", "reason": "窓の光", "response_ms": ""}, "reason"),
                ({"trial": "4"}, "計画の 3 回"), ({"op": "4"}, "段階と合いません"),
                ({"op": "5"}, "段階と合いません"), ({"stage": "committed"}, "段階と合いません"),
                ({"position": "top"}, "position"), ({"candidate": "other"}, "candidate"),
                ({"ime": "C:/Users/me"}, "ime"), ({"os": "窓"}, "os")):
            with self.subTest(changes=changes):
                self.assert_rejected(text, [{**rows[0], **changes}, *rows[1:]])
        self.assert_rejected("記録がありません", [])

    def test_columns_cannot_be_added(self):
        text = k04.to_csv(complete(), k04.INPUT_COLUMNS)
        header, *lines = text.splitlines()
        for name in ("key", "text", "path"):
            with self.assertRaises(k04.LogError):
                k04.read_logs([f"{header},{name}\n{lines[0]},x\n"], PLAN)
        with self.assertRaisesRegex(k04.LogError, "列の数"):
            k04.read_logs([f"{header}\n{lines[0]},x\n"], PLAN)

    def test_plan(self):
        for old, new in (("short,head,3", "short,head,0"), ("short,head", "short,middle"),
                         ("short,head,3,3,1\n", ""), ("trials", "runs")):
            with self.assertRaises(k04.LogError):
                k04.read_plan(k04_sample.PLAN.replace(old, new, 1))


class CommandTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name)
        for name, text in {**LOGS, "plan.csv": k04_sample.PLAN}.items():
            (self.folder / name).write_text(text, encoding="utf-8")
        self.logs = [self.folder / n for n in LOGS]
        self.plan = ("--plan", self.folder / "plan.csv")

    def test_sample_files_are_current(self):
        for name, text in k04_sample.build_all().items():
            self.assertEqual((k04_sample.SAMPLE / name).read_bytes(), text.encode(), name)

    def test_output_and_original_logs_are_kept(self):
        before = [p.read_bytes() for p in self.logs]
        code, out, err = run(k04, *self.logs, *self.plan)
        self.assertEqual(code, 0)
        self.assertEqual(out, k04_sample.build_all()["summary-synthetic.csv"])
        for text in ("再測定の値を採用: avalonia long middle trial 2 composing",
                     "測定不能: avalonia long end trial 3 committed",
                     "集計を保留: tauri long head trial 3", "架空のログ"):
            self.assertIn(text, err)
        code, out, _ = run(k04, *self.logs, *self.plan, "--values")
        self.assertEqual(out, k04_sample.build_all()["values-synthetic.csv"])
        self.assertEqual([p.read_bytes() for p in self.logs], before)

    def test_measured_log_with_short_plan_writes_nothing(self):
        log, target = self.folder / "measured.csv", self.folder / "out.csv"
        log.write_text(k04.to_csv(measured(complete()), k04.INPUT_COLUMNS), encoding="utf-8")
        code, out, err = run(k04, log, *self.plan, "--out", target)
        self.assertEqual((code, out), (2, ""))
        self.assertIn("正式な測定計画", err)
        self.assertFalse(target.exists())

    def test_does_not_overwrite(self):
        target = self.folder / "out.csv"
        self.assertEqual(run(k04, *self.logs, *self.plan, "--out", target)[0], 0)
        before = target.read_bytes()
        self.assertEqual(run(k04, *self.logs, *self.plan, "--out", target)[0], 2)
        self.assertEqual(target.read_bytes(), before)

    def test_b_and_k_logs_do_not_mix(self):
        b_log = BENCHMARKS / "sample/trials-synthetic.csv"
        b_plan = BENCHMARKS / "sample/plan-synthetic.csv"
        for logs in ((self.logs[0],), (b_log, self.logs[0])):
            code, out, err = run(summarize, *logs, "--plan", b_plan)
            self.assertEqual((code, out), (2, ""))
            self.assertIn("列名", err)
        code, out, _ = run(k04, self.logs[0], b_log, *self.plan)
        self.assertEqual((code, out), (2, ""))
        columns = next(csv.reader([(k04_sample.SAMPLE / "summary-synthetic.csv")
                                   .read_text(encoding="utf-8").splitlines()[0]]))
        self.assertFalse({"target", "p95_ms"} & set(columns))


if __name__ == "__main__":
    unittest.main()
