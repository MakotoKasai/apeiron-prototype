import io
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from decimal import Decimal
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import compare_extracts
import make_sample
import summarize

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
        self.summary = summarize.summarize(self.rows)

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
        for column in summarize.CONDITIONS:
            other = {**base, column: "other"}
            self.assertEqual(len(summarize.summarize([base, other])), 2, column)

    def test_typing_target(self):
        typing = {"scenario": "B04"}
        at_limit = self.pick(**typing, input_kind="composing", image_loading="no")
        self.assertEqual((at_limit["p95_ms"], at_limit["target"]), ("100", "met"))
        over = self.pick(**typing, input_kind="committed")
        self.assertEqual((over["median_ms"], over["p95_ms"], over["target"]),
                         ("100", "101", "not_met"))
        gap = self.pick(**typing, image_loading="yes")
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
        self.assertEqual(self.pick(run="3")["target"], "not_met")

    def test_video_frames(self):
        row = self.pick(method="video", candidate="avalonia")
        self.assertEqual((row["median_ms"], row["p95_ms"]), ("75", "100"))
        self.assertEqual(self.pick(candidate="photo-mechanic")["target"], "")

    def test_pooling_uses_all_trials(self):
        pooled = summarize.summarize(self.rows, True)
        row = self.pick(pooled, runs="3")
        self.assertEqual([row[c] for c in ("run", "attempts", "valid", "median_ms", "p95_ms")],
                         ["all", "12", "10", "70", "301"])

    def test_committed_sample_is_current(self):
        for name, text in make_sample.build_all().items():
            self.assertEqual((make_sample.SAMPLE / name).read_text(encoding="utf-8"), text)
        self.assertTrue(all(r["data_origin"] == "synthetic" for r in self.rows))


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
            summarize.summarize(rows)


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
        self.assertEqual(run(summarize, source, "--out", out)[0], 0)
        expected = (make_sample.SAMPLE / "summary-synthetic.csv").read_bytes()
        self.assertEqual(out.read_bytes(), expected)
        code, text = run(summarize, source, "--out", out)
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
