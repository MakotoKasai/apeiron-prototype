"""measure.py の、記録の置き方と準備済みの目印の試験。アプリは起動せず、起動した代わりの記録を書く。"""

from __future__ import annotations

import contextlib
import csv
import io
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import measure  # noqa: E402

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


if __name__ == "__main__":
    unittest.main()
