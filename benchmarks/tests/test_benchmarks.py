import io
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
        photo = {**make_sample.BASE, "phase": "initial"}
        rows = self.rows((1,), 149, **photo)
        row = self.pooled(rows, photos=150)
        self.assertEqual((row["planned_runs"], row["missing"], row["target"]),
                         ("1", "0", "met"))
        for photos in (None, 151):
            with self.assertRaises(summarize.LogError):
                self.pooled(rows, photos=photos)

    def test_different_condition_does_not_fill_a_run(self):
        rows = self.rows((1, 3)) + self.rows((2,), os_cache="unknown")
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


class InvalidLogTest(unittest.TestCase):
    def test_rejects(self):
        for changes in (
            {"candidate": "other"}, {"os": "C:/Users/name"}, {"os": "Windows 11\\x"},
            {"commit": "none"}, {"metric": "first_photo"}, {"input_kind": "none"},
            {"started_ms": ""}, {"ended_ms": "1"}, {"ended_ms": "NaN"}, {"ended_ms": "-1"},
            {"status": "undrawn"}, {"frames": "3"}, {"trial": "21"}, {"trial": "0"},
            {"input_mode": "hold"}, {"input_mode": "hold", "repeat_ms": "33"},
            {"method": "video"},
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
