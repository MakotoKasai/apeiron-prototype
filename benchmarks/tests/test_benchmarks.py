import io
import re
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from decimal import Decimal
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import compare_extracts
import make_sample
import summarize

PLAN = summarize.read_plan(make_sample.PLAN)
REAL_PLAN = summarize.read_plan(summarize.DEFAULT_PLAN.read_text(encoding="utf-8"))
LOG = make_sample.build_log()
HEADER, *LINES = LOG.splitlines()


def log(**changes) -> str:
    """先頭の試行の列だけを書き換えた 1 行のログ。"""
    values = dict(zip(summarize.INPUT_COLUMNS, LINES[0].split(","))) | changes
    return HEADER + "\n" + ",".join(values.values()) + "\n"


def run(module, *argv) -> tuple[int, str]:
    text = io.StringIO()
    with redirect_stdout(text), redirect_stderr(text):
        code = module.main([str(a) for a in argv])
    return code, text.getvalue()


class StatisticsTest(unittest.TestCase):
    def test_median(self):
        self.assertEqual(summarize.median([Decimal(v) for v in (300, 40, 80, 60)]), 70)
        self.assertEqual(summarize.median([Decimal(v) for v in (9, 1, 5)]), 5)

    def test_percentile_boundary(self):
        for values, expected in (([100] * 19 + [101], 100), ([100] * 18 + [101] * 2, 101),
                                 ([7], 7), (list(range(1, 22)), 20), (list(range(1, 101)), 95)):
            self.assertEqual(summarize.percentile95([Decimal(v) for v in values]), expected)


class SummaryTest(unittest.TestCase):
    def setUp(self):
        self.rows = summarize.read_log(LOG)
        self.summary = summarize.summarize(self.rows, PLAN)

    def pick(self, rows=None, **conditions):
        found = [r for r in rows or self.summary
                 if all(r[k] == v for k, v in conditions.items())]
        self.assertEqual(len(found), 1)
        return found[0]

    def test_every_condition_is_separate(self):
        self.assertEqual(len(self.summary), len(make_sample.CASES))
        self.assertEqual(sum(int(r["attempts"]) for r in self.summary), len(self.rows))

    def test_each_condition_column_splits_groups(self):
        base = summarize.read_log(log())[0]
        anything = [{**dict.fromkeys(summarize.PLAN_KEYS, "*"), "runs": "9", "trials": "20"}]
        for column in summarize.CONDITIONS:
            other = {**base, column: "2" if column == "run" else "other"}
            self.assertEqual(len(summarize.summarize([base, other], anything)), 2, column)

    def test_typing_target(self):
        typing = {"scenario": "B04"}
        at_limit = self.pick(**typing, input_kind="composing", image_loading="no")
        self.assertEqual((at_limit["p95_ms"], at_limit["target"]), ("100", "met"))
        over = self.pick(**typing, input_kind="committed", image_loading="no")
        self.assertEqual((over["median_ms"], over["p95_ms"], over["target"]),
                         ("100", "101", "not_met"))
        gap = self.pick(**typing, input_kind="composing", image_loading="yes")
        self.assertEqual((gap["attempts"], gap["missing"], gap["target"]),
                         ("18", "2", "incomplete"))

    def test_undrawn_and_failed_are_not_zero(self):
        row = self.pick(run="2")
        self.assertEqual([row[c] for c in ("attempts", "valid", "failed", "undrawn", "median_ms")],
                         ["4", "2", "1", "1", "60"])
        self.assertEqual(row["target"], "incomplete")
        empty = self.pick(prefetch="0")
        self.assertEqual([empty[c] for c in ("valid", "median_ms", "p95_ms", "target")],
                         ["0", "", "", "not_measurable"])

    def test_photo_target_edges(self):
        self.assertEqual(self.pick(run="1", candidate="avalonia", drive="ssd", prefetch="2",
                                   method="internal", input_mode="auto")["target"], "met")
        self.assertEqual(self.pick(run="3", scenario="B03")["target"], "not_met")

    def test_video_frames(self):
        row = self.pick(method="video", candidate="avalonia")
        self.assertEqual((row["median_ms"], row["p95_ms"]), ("75", "100"))
        self.assertEqual(self.pick(candidate="photo-mechanic")["target"], "")

    def test_pooling_uses_all_trials(self):
        pooled = summarize.summarize(self.rows, PLAN, pool_runs=True)
        row = self.pick(pooled, runs="3")
        self.assertEqual([row[c] for c in ("run", "attempts", "valid", "median_ms", "p95_ms")],
                         ["all", "12", "10", "70", "301"])

    def test_committed_sample_is_current(self):
        for name, text in make_sample.build_all().items():
            self.assertEqual((make_sample.SAMPLE / name).read_text(encoding="utf-8"), text)
        self.assertTrue(all(r["data_origin"] == "synthetic" for r in self.rows))


class PlanTest(unittest.TestCase):
    TYPING = {**make_sample.TYPING, "input_kind": "committed", "image_loading": "yes"}

    def rows(self, runs, count=20, **changes) -> list[dict]:
        case = {**self.TYPING, **changes}
        cases = [({**case, "run": str(run)}, count, [100] * count) for run in runs]
        with mock.patch.object(make_sample, "CASES", cases):
            return summarize.read_log(make_sample.build_log())

    def pooled(self, rows, **options) -> dict[str, str]:
        found = summarize.summarize(rows, REAL_PLAN, pool_runs=True, **options)
        self.assertEqual(len(found), 1)
        return found[0]

    def test_missing_run_is_counted(self):
        row = self.pooled(self.rows((1, 3)))
        self.assertEqual(
            [row[c] for c in ("runs", "planned_runs", "missing_runs", "valid", "missing",
                              "p95_ms", "target")],
            ["2", "3", "2", "40", "20", "100", "incomplete"])
        for runs, missing in (((1,), "2 3"), ((2, 3), "1"), ((1, 2), "3")):
            self.assertEqual(self.pooled(self.rows(runs))["missing_runs"], missing)

    def test_all_runs_present(self):
        row = self.pooled(self.rows((1, 2, 3)))
        self.assertEqual(
            [row[c] for c in ("runs", "missing_runs", "valid", "missing", "p95_ms", "target")],
            ["3", "", "60", "0", "100", "met"])

    def test_single_runs_are_judged_alone(self):
        for row in summarize.summarize(self.rows((1, 3)), REAL_PLAN):
            self.assertEqual((row["planned_runs"], row["missing"], row["target"]),
                             ("1", "0", "met"))

    def test_initial_measurement_needs_one_run(self):
        photo = {**make_sample.BASE, "phase": "initial", "os_cache": "after_reboot"}
        rows = self.rows((1,), 149, **photo)
        row = self.pooled(rows, photos=150)
        self.assertEqual((row["planned_runs"], row["missing"], row["target"]),
                         ("1", "0", "met"))
        for photos in (None, 151):
            with self.assertRaises(summarize.LogError):
                self.pooled(rows, photos=photos)

    def test_different_condition_does_not_fill_a_run(self):
        rows = self.rows((1, 3)) + self.rows((2,), display_scale="125")
        found = summarize.summarize(rows, REAL_PLAN, pool_runs=True)
        self.assertEqual({r["target"] for r in found}, {"incomplete"})

    def test_rejects_rows_outside_plan(self):
        for rows in (self.rows((4,)), self.rows((1,), 19),
                     self.rows((1,), 149, **make_sample.BASE | {"prefetch": "1"})):
            with self.assertRaises(summarize.LogError):
                summarize.summarize(rows, REAL_PLAN, photos=150)

    def test_unrecorded_conditions_are_listed(self):
        names = summarize.unrecorded(self.rows((1,)), REAL_PLAN)
        self.assertEqual(sum("B04" in n for n in names), 3)
        self.assertTrue(all(n.startswith("avalonia ") for n in names))
        mechanic = make_sample.BASE | make_sample.VIDEO | make_sample.MECHANIC
        with mock.patch.object(make_sample, "CASES", [(mechanic, 20, [12] * 20)]):
            rows = summarize.read_log(make_sample.build_log())
        self.assertEqual(summarize.unrecorded(rows, REAL_PLAN), [])

    def test_plan_matches_agreed_counts(self):
        runs = {}
        for item in REAL_PLAN:
            key = (item["scenario"], item["method"])
            runs[key] = runs.get(key, 0) + int(item["runs"])
        self.assertEqual(runs, {
            ("B01", "internal"): 8, ("B02", "internal"): 8, ("B03", "internal"): 14,
            ("B03", "video"): 1, ("B04", "internal"): 12, ("B05", "internal"): 3})

    def test_scenario_wildcard_is_rejected(self):
        bad = make_sample.PLAN.replace("app,B04", "app,*", 1)
        line = make_sample.PLAN[:make_sample.PLAN.index("app,B04")].count("\n") + 1
        with self.assertRaisesRegex(
                summarize.LogError, rf"{line} 行目: scenario .*B01 / B02 / B03 / B04 / B05"):
            summarize.read_plan(bad)
        with tempfile.TemporaryDirectory() as folder:
            log_file, plan_file, out = (Path(folder) / n for n in ("log.csv", "plan.csv", "out.csv"))
            log_file.write_text(LOG, encoding="utf-8")
            plan_file.write_text(bad, encoding="utf-8")
            code, text = run(summarize, log_file, "--plan", plan_file, "--out", out)
            self.assertEqual(code, 2)
            self.assertIn("scenario", text)
            self.assertNotIn("candidate,commit", text)
            self.assertFalse(out.exists())

    def test_other_columns_accept_wildcard(self):
        header = ",".join(summarize.PLAN_COLUMNS)
        stars = ",".join("B04" if c == "scenario" else "*" for c in summarize.PLAN_KEYS)
        plan = summarize.read_plan(f"{header}\n{stars},3,20\n")
        rows = self.rows((1, 2, 3))
        found = summarize.summarize(rows, plan, pool_runs=True)
        self.assertEqual([r["target"] for r in found], ["met"])
        self.assertEqual(summarize.unrecorded(rows, plan), [])

    def test_rejects_broken_plan(self):
        text = summarize.DEFAULT_PLAN.read_text(encoding="utf-8")
        for bad in ("", text.replace("app,B01", "other,B01"), text.replace(",3,20", ",0,20"),
                    text.replace("photos-1", "all"), text + "x\n"):
            with self.assertRaises(summarize.LogError):
                summarize.read_plan(bad)


class RealPlanTest(unittest.TestCase):
    """標準の測定計画で、正しい条件を通し、違う条件を理由付きで拒否する。"""

    TYPING = make_sample.BASE | make_sample.TYPING
    SEARCH = make_sample.BASE | {"scenario": "B05", "metric": "result_drawn",
                                 "input_mode": "none", "repeat_ms": "none"}
    FOUR = [{"input_kind": k, "image_loading": i} for k, i in summarize.TYPING_CONDITIONS]

    def log(self, cases) -> str:
        with mock.patch.object(make_sample, "CASES", cases):
            return make_sample.build_log()

    def summary(self, cases, pool=True):
        return summarize.summarize(summarize.read_log(self.log(cases)), REAL_PLAN, 150, pool)

    def typing(self, values=None, runs=(1, 2, 3), skip=None, **changes):
        """4 条件 × 3 回の架空の記録。values は「条件の番号 → 1 回分の値」。"""
        return [({**self.TYPING, **c, **changes, "run": str(run)}, 20,
                 (values or {}).get(i, [100] * 20))
                for i, c in enumerate(self.FOUR) if i != skip for run in runs]

    def overall(self, cases):
        return summarize.typing_overall(self.summary(cases), "avalonia", "synthetic")

    def test_accepts_planned_conditions(self):
        photo = make_sample.BASE
        cases = self.typing() + [({**self.SEARCH, "metric": m}, 20, [5] * 20)
                                 for m in summarize.METRICS["B05"]]
        initial = {"phase": "initial", "os_cache": "after_reboot"}
        for changes in ({}, {"drive": "hdd"}, initial, {**initial, "drive": "hdd"},
                        {"prefetch": "0"},
                        {"input_mode": "hold", "repeat_ms": "33", "initial_delay_ms": "250"}):
            cases.append(({**photo, **changes}, 149, [50] * 149))
        cases.append(({**photo, **make_sample.VIDEO}, 20, [12] * 20))
        cases.append(({**photo, **make_sample.VIDEO, **make_sample.MECHANIC}, 20, [12] * 20))
        startup = {"scenario": "B01", "metric": "init_done", "input_mode": "none",
                   "repeat_ms": "none"}
        cases.append(({**photo, **startup}, 1, [900]))
        cases.append(({**photo, **startup, **initial}, 1, [900]))
        self.assertEqual(len(self.summary(cases, pool=False)), len(cases))

    def test_rejects_other_conditions_with_reason(self):
        for base, count in ((self.TYPING | self.FOUR[0], 20), (self.SEARCH, 20)):
            wrong = [{"drive": "hdd"}, {"phase": "initial", "os_cache": "after_reboot"}]
            if base["scenario"] == "B04":
                wrong += [{"prefetch": "0"}, {"cache_limit": "4"}]
            for changes in wrong:
                with self.subTest(scenario=base["scenario"], changes=changes):
                    column = next(iter(changes))
                    with self.assertRaisesRegex(
                            summarize.LogError, f"{column} は {changes[column]}（計画は "):
                        self.summary([({**base, **changes}, count, [5] * count)])
        for base in (self.TYPING | self.FOUR[0], self.SEARCH, make_sample.BASE,
                     make_sample.BASE | make_sample.VIDEO):
            for state in ("unknown", "after_reboot"):
                with self.assertRaisesRegex(summarize.LogError, "2 行目: 再表示.*warm だけ"):
                    self.summary([({**base, "os_cache": state}, 20, [5] * 20)])
        initial = make_sample.BASE | {"phase": "initial", "os_cache": "warm"}
        with self.assertRaisesRegex(summarize.LogError, "os_cache は warm（計画は after_reboot）"):
            self.summary([(initial, 149, [5] * 149)])

    def test_rejected_log_leaves_no_output(self):
        with tempfile.TemporaryDirectory() as folder:
            source, out = Path(folder) / "log.csv", Path(folder) / "out.csv"
            for changes in ({"drive": "hdd"}, {"os_cache": "unknown"}):
                source.write_text(self.log(self.typing(**changes)), encoding="utf-8")
                code, text = run(summarize, source, "--pool-runs", "--out", out)
                self.assertEqual((code, out.exists()), (2, False))
                self.assertNotIn("機械判定", text)

    def test_typing_needs_all_four_conditions(self):
        self.assertEqual(self.overall(self.typing()), ("met", []))
        for number in range(4):
            slow = self.overall(self.typing({number: [100] * 18 + [101] * 2}))
            self.assertEqual((slow[0], len(slow[1])), ("not_met", 1))
            absent = self.overall(self.typing(skip=number))
            self.assertEqual((absent[0], len(absent[1])), ("incomplete", 1))
            self.assertIn("記録なし", absent[1][0])
        self.assertEqual(self.overall(self.typing(runs=(1, 3)))[0], "incomplete")
        undrawn = self.typing({2: [50] * 19 + ["undrawn"]})
        self.assertEqual(self.overall(undrawn)[0], "incomplete")

    def test_one_slow_condition_is_not_hidden_by_pooling(self):
        # 4 条件を混ぜれば 240 件中 6 件の超過で目標内になるが、条件別では超過する
        cases = self.typing({0: [50] * 18 + [101] * 2, 1: [50] * 20, 2: [50] * 20, 3: [50] * 20})
        everything = [v for _, _, values in cases for v in map(Decimal, values)]
        self.assertLessEqual(summarize.percentile95(everything), 100)
        rows = self.summary(cases)
        self.assertEqual(sorted(r["target"] for r in rows), ["met"] * 3 + ["not_met"])
        self.assertEqual(self.overall(cases)[0], "not_met")

    def test_typing_conditions_must_share_build(self):
        other = [({**c, "commit": "1111111"} if c["input_kind"] == "committed" else c, n, v)
                 for c, n, v in self.typing()]
        result, reasons = self.overall(other)
        self.assertEqual(result, "incomplete")
        self.assertIn("commit", reasons[0])
        # 1 条件の中で混ざった場合は、回が足りない 2 行に分かれる
        mixed = self.typing()
        mixed[0] = ({**mixed[0][0], "commit": "1111111"}, *mixed[0][1:])
        self.assertEqual(self.overall(mixed)[0], "incomplete")

    def test_typing_conditions_must_share_end_event(self):
        same = self.typing(end_event="painted")
        self.assertEqual(self.overall(same), ("met", []))
        for number, condition in enumerate(self.FOUR):
            with self.subTest(condition=condition):
                other = [({**c, "end_event": "queued"}, n, v) if c | condition == c else (c, n, v)
                         for c, n, v in same]
                # 条件ごとには目標内でも、測った区間が違うので 4 条件では判定できない
                self.assertEqual({r["target"] for r in self.summary(other)}, {"met"})
                self.assertEqual(self.overall(other),
                                 ("incomplete", ["4 条件でそろっていない列: end_event"]))

    def test_overall_is_printed_apart_from_csv(self):
        with tempfile.TemporaryDirectory() as folder:
            source, out = Path(folder) / "log.csv", Path(folder) / "out.csv"
            source.write_text(self.log(self.typing()), encoding="utf-8")
            code, text = run(summarize, source, "--pool-runs", "--out", out)
            self.assertEqual(code, 0)
            self.assertIn("avalonia synthetic met。最終判定は測定票で行う", text)
            self.assertNotIn("機械判定", out.read_text(encoding="utf-8"))


class RemeasureTest(unittest.TestCase):
    """測定票の記入例が、機械判定と再測定の決まりの両方に合うことを確かめる。"""

    SHEET = Path(__file__).resolve().parents[2] / "docs/measurement-sheet.md"
    WORDS = {"met": "達成", "not_met": "未達成", "incomplete": "未達成"}

    def machine(self, run2) -> str:
        """run 2 だけを差し替えた B04 の 1 条件の機械判定。None は記録なし。"""
        case = make_sample.BASE | make_sample.TYPING | RealPlanTest.FOUR[0]
        runs = {1: [90] * 20, 2: run2, 3: [90] * 20}
        cases = [({**case, "run": str(n)}, 20, v) for n, v in runs.items() if v is not None]
        with mock.patch.object(make_sample, "CASES", cases):
            rows = summarize.read_log(make_sample.build_log())
        return summarize.summarize(rows, REAL_PLAN, pool_runs=True)[0]["target"]

    def test_examples_in_sheet(self):
        gap, undrawn = [90] * 19, [90] * 19 + ["undrawn"]
        good, slow = [90] * 20, [90] * 16 + [150] * 4
        # 例: （元の run 2, 集計に入れる run 2, 最終判定）
        examples = {
            "例 1": (None, good, "達成"),
            "例 2": (gap, good, "達成"),
            "例 3": (undrawn, undrawn, "未達成"),
            "例 4": (gap[:-1] + ["undrawn"], good, "未達成"),
            "例 5": (slow, slow, "未達成"),
            "例 6": (slow, good, "達成"),
            "例 7": (undrawn, good, "達成"),
            "例 8": (undrawn, undrawn, "未達成"),
        }
        rows = {}
        for line in self.SHEET.read_text(encoding="utf-8").splitlines():
            cells = [c.strip() for c in line.strip("|").split("|")]
            if re.fullmatch(r"例 \d", cells[0]):
                rows[cells[0]] = cells
        self.assertEqual(list(rows), list(examples))
        for name, (before, adopted, final) in examples.items():
            with self.subTest(example=name):
                _, _, _, before_text, decision, adopted_text, final_text = rows[name]
                self.assertEqual(before_text, f"`{self.machine(before)}`")
                self.assertEqual(adopted_text, f"`{self.machine(adopted)}`")
                self.assertEqual("再測定を採用" in decision, adopted is good)
                self.assertEqual(final_text, final)
        # 例 4 だけは、集計が met でも元の未描画を理由に未達成とする
        differs = [n for n, (_, a, f) in examples.items() if self.WORDS[self.machine(a)] != f]
        self.assertEqual(differs, ["例 4"])


class InvalidLogTest(unittest.TestCase):
    def test_rejects(self):
        for changes in (
            {"candidate": "other"}, {"os": "C:/Users/name"}, {"os": "Windows 11\\x"},
            {"commit": "none"}, {"metric": "first_photo"}, {"input_kind": "none"},
            {"started_ms": ""}, {"ended_ms": "1"}, {"ended_ms": "NaN"}, {"ended_ms": "-1"},
            {"status": "undrawn"}, {"frames": "3"}, {"trial": "21"}, {"trial": "0"},
            {"input_mode": "hold"}, {"input_mode": "hold", "repeat_ms": "33"},
            {"method": "video"}, {"os_cache": "unknown"}, {"os_cache": "after_reboot"},
            {"method": "video", "started_ms": "", "ended_ms": "", "frames": "3", "fps": "0"},
        ):
            with self.subTest(changes=changes), self.assertRaisesRegex(
                    summarize.LogError, "2 行目"):
                summarize.read_log(log(**changes))

    def test_rejects_structure(self):
        for text in ("", "a,b\n", HEADER + "\n" + LINES[0] + ",x\n", HEADER + "\nx\n",
                     "\n".join([HEADER, LINES[0], LINES[0]])):
            with self.subTest(text=text[-20:]), self.assertRaises(summarize.LogError):
                summarize.read_log(text)

    def test_rejects_inconsistent_plan(self):
        second = LINES[1].split(",")
        second[summarize.INPUT_COLUMNS.index("planned_trials")] = "30"
        rows = summarize.read_log("\n".join([HEADER, LINES[0], ",".join(second)]))
        with self.assertRaises(summarize.LogError):
            summarize.summarize(rows, PLAN)


class CommandTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def write(self, name: str, text: str, encoding="utf-8") -> Path:
        path = self.root / name
        path.write_text(text, encoding=encoding, newline="")
        return path

    def test_out_does_not_overwrite(self):
        source = self.write("log.csv", LOG.replace("\n", "\r\n"), "utf-8-sig")
        out = self.root / "summary.csv"
        plan = self.write("plan.csv", make_sample.PLAN)
        self.assertEqual(run(summarize, source, "--plan", plan, "--out", out)[0], 0)
        expected = (make_sample.SAMPLE / "summary-synthetic.csv").read_bytes()
        self.assertEqual(out.read_bytes(), expected)
        code, text = run(summarize, source, "--plan", plan, "--out", out)
        self.assertEqual((code, out.read_bytes()), (2, expected))
        self.assertNotIn(str(self.root), text)

    def test_same_trial_in_two_logs(self):
        source = self.write("log.csv", LOG)
        self.assertEqual(run(summarize, source, source)[0], 2)

    def test_compare_extracts(self):
        head = "index,status,width,height,sha256\n"
        good = f"1,ok,1616,1080,{'a' * 64}\n"
        a = self.write("a.csv", head + good + f"2,ok,1616,1080,{'b' * 64}\n")
        self.assertEqual(run(compare_extracts, a, a)[0], 0)
        for second in (f"2,ok,1616,1080,{'c' * 64}\n", "2,missing,,,\n"):
            b = self.write("b.csv", head + good + second)
            code, text = run(compare_extracts, a, b)
            self.assertEqual(code, 1)
            self.assertIn("番号: 2", text)
        small = self.write("s.csv", head + f"1,ok,160,120,{'a' * 64}\n")
        self.assertEqual(run(compare_extracts, small, small)[0], 1)
        for bad in ("", head, head + good + good, head + good.replace("1,ok", "3,ok")):
            self.assertEqual(run(compare_extracts, a, self.write("x.csv", bad))[0], 2)
        self.assertEqual(run(compare_extracts, a, self.write("y.csv", head + good))[0], 2)


if __name__ == "__main__":
    unittest.main()
