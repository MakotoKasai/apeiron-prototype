"""measure.py の、記録の置き方と準備済みの目印の試験。アプリは起動せず、起動した代わりの記録を書く。"""

from __future__ import annotations

import contextlib
import csv
import io
import shutil
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import measure  # noqa: E402

REPOSITORY = Path(__file__).resolve().parents[3]
K04_COLUMNS = ["data_origin", "candidate", "commit", "build", "os", "ime", "display_scale", "interval_ms",
               "start_event", "end_event", "manuscript", "position", "trial", "measurement", "stage", "op",
               "status", "reason", "response_ms"]

COLUMNS = ["commit", "os", "drive", "phase", "run", "scenario", "metric", "status", "started_ms", "ended_ms"]
METRICS = {"B01": ["first_response", "init_done"], "B02": ["first_photo", "operable", "all_loaded"]}


class MeasureTest(unittest.TestCase):
    def setUp(self) -> None:
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        (self.root / "build-info.txt").write_text("コミット " + "a" * 40, encoding="utf-8")
        self.package = measure.Package(self.root)
        self.photos = self.root / "photos"
        self.photos.mkdir()
        self.launched: list[list[str]] = []
        self.fail = ""
        self.restarted = True
        for name, value in {
            "ROOT": self.root, "launch": self.launch, "os_name": lambda: "Windows 11 26H2",
            "started_at": lambda: time.time() + (60 if self.restarted else -60),
        }.items():
            patch = mock.patch.object(measure, name, value)
            patch.start()
            self.addCleanup(patch.stop)
        patch = mock.patch.object(measure.time, "sleep")
        patch.start()
        self.addCleanup(patch.stop)

    def launch(self, package, args, out, conditions, steps, prefetch=2) -> dict:
        self.assertFalse(package.marker.exists())
        self.launched.append([s["Do"] for s in steps])
        if self.fail:
            raise measure.MeasureError(self.fail)
        with out.open("w", encoding="utf-8", newline="") as file:
            writer = csv.DictWriter(file, COLUMNS, extrasaction="ignore", lineterminator="\n")
            writer.writeheader()
            for step in steps:
                for metric in METRICS.get(step["Do"], []):
                    writer.writerow(conditions | {"scenario": step["Do"], "metric": metric, "status": "ok",
                                                  "started_ms": "100", "ended_ms": "350.5"})
        return {"error": None, "photos": 4}

    def run_command(self, *words: str) -> tuple[int, str]:
        drives = ["--photos", str(self.photos), "--hold", "500", "33"] if "--drive" in words else []
        text = io.StringIO()
        with contextlib.redirect_stdout(text), contextlib.redirect_stderr(text):
            code = measure.main([*words, *drives])
        return code, text.getvalue()

    def prepare(self) -> None:
        self.assertEqual(0, self.run_command("reset")[0])

    def rows(self, path: Path) -> list[dict[str, str]]:
        return list(csv.DictReader(path.read_text(encoding="utf-8-sig").splitlines()))

    def files(self) -> dict[str, bytes]:
        return {str(p.relative_to(self.package.results)): p.read_bytes()
                for p in self.package.results.rglob("*") if p.is_file()}

    def test_初回の記録があれば_目印を消さずに止まり_測り終えたと書かない(self) -> None:
        self.prepare()
        self.assertEqual(0, self.run_command("initial", "--drive", "ssd")[0])
        self.prepare()
        before = self.files()
        self.launched.clear()
        code, text = self.run_command("initial", "--drive", "ssd")
        self.assertEqual(1, code)
        self.assertNotIn("終わりました", text)
        self.assertEqual([], self.launched)
        self.assertEqual(before, self.files())  # 目印も、前の記録もそのまま

    def test_追加測定は_既存の記録と別に3回ずつ残り_上書きしない(self) -> None:
        for drive in ("ssd", "hdd"):
            self.prepare()
            self.assertEqual(0, self.run_command("initial", "--drive", drive)[0])
        before = self.files()
        self.launched.clear()
        for drive in ("ssd", "hdd"):
            for number in (1, 2, 3):
                self.prepare()
                code, text = self.run_command("extra", "--drive", drive)
                self.assertEqual(0, code, text)
                self.assertIn(f"追加 {number} 回目を記録しました", text)
                self.assertFalse(self.package.marker.exists())
        self.assertEqual([["B01"]] * 3 + [["B01", "B02"]] * 3, self.launched)
        after = self.files()
        self.assertEqual(before, {name: after[name] for name in before})
        # 標準の集計が集める場所には、何も増えない
        self.assertEqual(2, len(list(self.package.results.glob("avalonia-*-run?.csv"))))
        rows = self.rows(measure.extra_log_of(self.package, "hdd", 3))
        self.assertEqual({"4"}, {row["run"] for row in rows})  # 標準の計画は run 1 だけ

        # 4 回目は、目印を消す前に止まる
        self.prepare()
        full = self.files()
        self.launched.clear()
        code, text = self.run_command("extra", "--drive", "hdd")
        self.assertEqual(1, code)
        self.assertIn("測っていません", text)
        self.assertEqual((full, []), (self.files(), self.launched))

        code, text = self.run_command("extra-summary")
        self.assertEqual(0, code)
        self.assertIn("SSD: 3/3", text)
        [summary] = self.package.extra.glob("summary-extra-*.csv")
        rows = self.rows(summary)
        self.assertEqual(3 * 2 + 3 * 5, len(rows))
        self.assertEqual({"250.5"}, {row["ms"] for row in rows})

    def test_再起動していなければ_目印を残して止まる(self) -> None:
        self.prepare()
        self.restarted = False
        for command in ("initial", "extra"):
            self.assertEqual(1, self.run_command(command, "--drive", "hdd")[0])
        self.assertTrue(self.package.marker.exists())
        self.assertEqual([], self.launched)

    def test_続けて2回は測れない(self) -> None:
        self.prepare()
        self.assertEqual(0, self.run_command("extra", "--drive", "ssd")[0])
        code, text = self.run_command("extra", "--drive", "ssd")
        self.assertEqual(1, code)
        self.assertIn("先に reset", text)
        self.assertEqual(1, len(self.launched))

    def test_途中で止まった追加の回は_記録した回に数えない(self) -> None:
        self.prepare()
        self.fail = "写真のフォルダを開けません"
        code, text = self.run_command("extra", "--drive", "hdd")
        self.assertEqual(1, code)
        self.assertIn(self.fail, text)
        self.assertNotIn("記録しました", text)
        self.assertEqual(0, measure.extra_done(self.package, "hdd"))
        self.fail = ""
        self.prepare()
        self.assertIn("追加 1 回目を記録しました", self.run_command("extra", "--drive", "hdd")[1])

    def test_再表示は_記録のある回だけを飛ばし_1回も測らなければそう伝える(self) -> None:
        command = ("redisplay", "--drive", "hdd", "--runs", "2")
        self.assertIn("終わりました", self.run_command(*command)[1])
        self.launched.clear()
        code, text = self.run_command(*command)
        self.assertEqual((0, []), (code, self.launched))
        self.assertNotIn("終わりました", text)
        self.assertIn("測っていません", text)


class K04Test(unittest.TestCase):
    """K04 の 18 試行の進め方。原稿の初期化・照合・集計は、共通の道具をそのまま使う。"""

    def setUp(self) -> None:
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        (self.root / "build-info.txt").write_text("コミット " + "a" * 40, encoding="utf-8")
        self.package = measure.Package(self.root)
        here = self.root / "measure"
        shutil.copytree(REPOSITORY / "shared/test-data", here / "testdata",
                        ignore=shutil.ignore_patterns("tests", "__pycache__"))
        shutil.copyfile(REPOSITORY / "benchmarks/k04_summarize.py", here / "k04_summarize.py")
        (here / "k04").mkdir()
        shutil.copyfile(REPOSITORY / "benchmarks/k04/plan.csv", here / "k04" / "plan.csv")
        self.tried: list[str] = []
        self.behave = lambda name: "ok"
        self.returned: dict = {}
        for name, value in {"ROOT": self.root, "HERE": here, "launch": self.launch,
                            "os_name": lambda: "Windows 11 26H2"}.items():
            patch = mock.patch.object(measure, name, value)
            patch.start()
            self.addCleanup(patch.stop)
        patch = mock.patch.object(measure.time, "sleep")
        patch.start()
        self.addCleanup(patch.stop)
        self.assertEqual(0, measure.testdata(self.package, "k-prepare").returncode)

    def launch(self, package, args, out, conditions, steps, prefetch=2, workspace=None) -> dict:
        item = steps[0]["Manuscript"]
        name = f"{item['Measurement']}-{item['Kind']}-{item['Position']}-{item['Trial']}"
        self.tried.append(name)
        how = self.behave(name)
        if how == "lost":
            raise measure.AppLost("アプリが結果を書かずに終わりました")
        note = workspace / "notes" / item["File"]
        text = note.read_bytes().decode()
        self.assertTrue(text[:item["Offset"]].endswith(item["Before"]))
        stopped = how == "stopped"
        if not stopped:
            added = "光が窓に落ちる" * (2 if how == "doubled" else 1)
            note.write_bytes((text[:item["Offset"]] + added + text[item["Offset"]:]).encode())
        with out.open("w", encoding="utf-8", newline="") as file:
            writer = csv.writer(file, lineterminator="\n")
            writer.writerow(K04_COLUMNS)
            for op in range(1, 42):
                reason = "aborted" if stopped else "not_drawn" if how == "late" and op == 5 else "none"
                writer.writerow([
                    *(conditions[c] for c in K04_COLUMNS[:1]), "avalonia", conditions["commit"], "release",
                    conditions["os"], conditions["ime"], "100", "500", "before_send_input", "drawn", item["Kind"],
                    item["Position"], item["Trial"], item["Measurement"], "committed" if op == 41 else "composing",
                    op, "ok" if reason == "none" else "missing", reason, op if reason == "none" else ""])
        return {"stopped": "止めました"} if stopped else {
            "saved": True, "opened": True, "reopened": True, "scrolled_px": 0} | self.returned

    def run_command(self, command: str) -> tuple[int, str]:
        ime = [] if command == "k04-summary" else ["--ime", "ATOK 36.0.5"]
        text = io.StringIO()
        with contextlib.redirect_stdout(text), contextlib.redirect_stderr(text):
            code = measure.main([command, *ime])
        return code, text.getvalue()

    def summary(self, name: str) -> list[dict[str, str]]:
        code, text = self.run_command("k04-summary")
        self.assertEqual(0, code, text)
        [path] = self.package.results.glob(f"{name}-*.csv")
        return list(csv.DictReader(path.read_text(encoding="utf-8-sig").splitlines()))

    def test_欠測した試行だけを1回測り直し_全部そろえば集計できる(self) -> None:
        self.behave = lambda name: "late" if name == "initial-long-middle-2" else "ok"
        code, text = self.run_command("k04")
        self.assertEqual(0, code, text)
        self.assertEqual(18, sum(n.startswith("initial") for n in self.tried))
        self.assertEqual(["retest-1-long-middle-2"], self.tried[18:])
        self.assertEqual(0, self.run_command("k04")[0])
        self.assertEqual(19, len(self.tried))  # 終わった試行は繰り返さない
        rows = self.summary("k04-summary")
        self.assertEqual(4, len(rows))
        self.assertEqual({"complete"}, {row["state"] for row in rows})

    def test_止まった試行は欠測として残り_続きから始まる(self) -> None:
        self.behave = lambda name: "stopped" if name == "initial-short-head-2" else \
            "lost" if name == "initial-short-end-1" else "ok"
        self.assertEqual(1, self.run_command("k04")[0])
        self.assertEqual(2, len(self.tried))
        self.assertEqual(1, self.run_command("k04")[0])
        self.assertEqual("initial-short-end-1", self.tried[-1])
        code, text = self.run_command("k04")
        self.assertEqual(0, code, text)
        self.assertEqual(["retest-1-short-head-2", "retest-1-short-end-1"], self.tried[-2:])
        self.assertEqual({"complete"}, {row["state"] for row in self.summary("k04-summary")})

    def test_期待値と違う原稿は_残してから戻し_照合の不一致を記録する(self) -> None:
        self.behave = lambda name: "doubled" if name == "initial-short-head-1" else "ok"
        code, text = self.run_command("k04")
        self.assertEqual(0, code, text)
        self.assertIn("期待値と違います", text)
        [kept] = self.package.k04.glob("kept-short-*.md")
        self.assertTrue(kept.read_text(encoding="utf-8").startswith("光が窓に落ちる" * 2))
        checks = self.summary("k04-checks")
        self.assertEqual(["False"], [r["verified"] for r in checks if r["verified"] != "True"])

    def test_試しは_前からあるファイルとフォルダに触れない(self) -> None:
        k04 = self.package.k04
        kept = {k04 / name: name for name in (
            "check.csv", "check.json", "check-working.csv", "check-notes.md", "check-folder/memo.md")}
        for path, text in kept.items():
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(text, encoding="utf-8")
        before = sorted(k04.rglob("*"))
        for how, code in (("ok", 0), ("stopped", 1), ("lost", 1)):
            with self.subTest(how):
                self.behave = lambda name, how=how: how
                self.assertEqual(code, self.run_command("k04-check")[0])
                self.assertEqual(before, sorted(k04.rglob("*")))
                for path, text in kept.items():
                    self.assertEqual(text, path.read_text(encoding="utf-8"))

    def test_試しは_開き直しの失敗と不一致と結果の欠落で止まる(self) -> None:
        for key in ("saved", "opened", "reopened"):
            for value in (False, None):
                with self.subTest(key=key, value=value):
                    self.returned = {key: value}
                    code, text = self.run_command("k04-check")
                    self.assertEqual(1, code, text)
                    self.assertNotIn("準備はできています", text)

    def test_本測定は_開き直しの結果を個別に残して知らせる(self) -> None:
        self.returned = {"opened": False, "reopened": False}
        with mock.patch.object(measure, "RUNS", 1):
            code, text = self.run_command("k04")
        self.assertEqual(0, code, text)
        self.assertIn("保存した原稿を開き直せません", text)
        self.assertIn("問題のあった試行があります", text)
        # 集計は 18 試行の計画と比べるので、確認用の CSV だけを見る
        rows = self.summary("k04-checks")
        self.assertEqual({("True", "True", "False", "False")},
                         {(r["saved"], r["verified"], r["opened"], r["reopened"]) for r in rows})

    def test_試しは記録を残さず_原稿を元に戻す(self) -> None:
        self.assertEqual(0, self.run_command("k04-check")[0])
        self.assertEqual([], list(self.package.k04.iterdir()))
        self.assertEqual(0, measure.testdata(self.package, "k-verify").returncode)
        self.behave = lambda name: "late"
        self.assertEqual(1, self.run_command("k04-check")[0])
        self.assertEqual([], list(self.package.k04.iterdir()))


if __name__ == "__main__":
    unittest.main()
