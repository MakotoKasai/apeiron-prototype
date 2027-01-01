import io
import json
import os
import sqlite3
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import area
import jpeg
import records
import search_db
import testdata

MEMO_A = "workspace/memos/20270101_1430_a1000000.md"


def run(*argv) -> tuple[int, str]:
    text = io.StringIO()
    with redirect_stdout(text), redirect_stderr(text):
        code = testdata.main([str(a) for a in argv])
    return code, text.getvalue()


def make_link(test: unittest.TestCase, target: Path, link: Path) -> None:
    """リンクを作る。Windows で作成権限がないときだけ、理由を付けてその確認を省く。"""
    try:
        os.symlink(target, link, target_is_directory=target.is_dir())
    except OSError as error:
        if getattr(error, "winerror", None) != 1314:  # ERROR_PRIVILEGE_NOT_HELD
            raise
        test.skipTest("リンクの作成権限がない（WinError 1314）")


def make_folder_link(test: unittest.TestCase, target: Path, link: Path) -> None:
    """フォルダへのリンクを作る。Windows では、作成権限の要らないジャンクションを使う。"""
    if os.name == "nt":
        import _winapi
        _winapi.CreateJunction(str(target), str(link))
    else:
        make_link(test, target, link)


class AccessLog:
    """with の間に、folder の中を開くか列挙した処理を記録する。リンク経由も含む。"""

    active: "AccessLog | None" = None
    installed = False

    def __init__(self, folder: Path):
        self.folder = os.path.realpath(folder)
        self.found: list[str] = []

    def __enter__(self) -> "AccessLog":
        if not AccessLog.installed:  # 監査フックは外せないので、1 度だけ登録する
            sys.addaudithook(AccessLog.hook)
            AccessLog.installed = True
        AccessLog.active = self
        return self

    def __exit__(self, *_) -> None:
        AccessLog.active = None

    @staticmethod
    def hook(event: str, args: tuple) -> None:
        log = AccessLog.active
        if log is None or event not in ("open", "os.scandir", "os.listdir"):
            return
        if isinstance(args[0], (str, os.PathLike)):
            AccessLog.active = None  # 調べる処理そのものは記録しない
            if Path(os.path.realpath(args[0])).is_relative_to(log.folder):
                log.found.append(event)
            AccessLog.active = log


def snapshot(folder: Path) -> dict[str, bytes]:
    return {p.relative_to(folder).as_posix(): p.read_bytes()
            for p in folder.rglob("*") if p.is_file()}


class AreaCase(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name) / "日本語 フォルダ"
        self.root.mkdir()
        self.out = self.root / "work"

    def raw_folder(self, names) -> Path:
        folder = self.root / "raw"
        folder.mkdir()
        for name in names:
            (folder / name).write_bytes(b"dummy" + name.encode())
        return folder

    def edit(self, relative: str, old: str, new: str, candidate="avalonia") -> None:
        path = self.out / candidate / relative
        data = path.read_bytes()
        head, sep, tail = data.rpartition(old.encode())
        self.assertTrue(sep)
        path.write_bytes(head + new.encode() + tail)

    def failures(self, stage: str) -> list[str]:
        return [n for n, ok, _ in area.verify(self.out, "avalonia", stage) if not ok]


class PrepareTest(AreaCase):
    def test_candidates_get_identical_separate_copies(self):
        area.prepare(self.out)
        a, b = (snapshot(self.out / c) for c in area.CANDIDATES)
        self.assertEqual(a, b)
        self.assertEqual(self.failures("initial"), [])

    def test_rerun_writes_nothing_and_keeps_edits(self):
        area.prepare(self.out)
        self.edit(MEMO_A, "窓のひかり", "窓の光")
        (self.out / "avalonia/workspace/notes/自分のノート.md").write_text("残す", encoding="utf-8")
        (self.out / "avalonia/workspace/notes/sample.md").unlink()
        before = snapshot(self.out)
        report = area.prepare(self.out)["avalonia"]
        self.assertEqual(snapshot(self.out), before)
        self.assertEqual(report["changed"], [MEMO_A])
        self.assertEqual(report["missing"], ["workspace/notes/sample.md"])

    def test_resumes_after_interruption(self):
        real, calls = area._write_atomic, []

        def stop_midway(path, data):
            calls.append(path)
            if len(calls) == 6:
                raise OSError(28, "No space left on device")
            real(path, data)

        with mock.patch.object(area, "_write_atomic", stop_midway):
            code, text = run("prepare", "--out", self.out)
        self.assertEqual(code, 2)
        self.assertIn("もう一度実行", text)
        self.assertNotIn(str(self.root), text)
        self.assertEqual(run("prepare", "--out", self.out)[0], 0)
        self.assertEqual(self.failures("initial"), [])

    def test_refuses_folder_with_other_files(self):
        self.out.mkdir()
        (self.out / "制作記録.md").write_text("大切", encoding="utf-8")
        before = snapshot(self.root)
        self.assertEqual(run("prepare", "--out", self.out)[0], 2)
        self.assertEqual(run("clean", "--out", self.out, "--yes")[0], 2)
        self.assertEqual(snapshot(self.root), before)

    def test_refuses_link_to_outside(self):
        outside = self.root / "outside"
        outside.mkdir()
        area.prepare(self.out, ("avalonia",))
        make_link(self, outside, self.out / "tauri")
        with self.assertRaises(area.AreaError):
            area.prepare(self.out)
        self.assertEqual(list(outside.iterdir()), [])

    def check_temporary_file(self, link):
        outside = self.root / "外のファイル.txt"
        outside.write_bytes("残す".encode())
        area.prepare(self.out, ("avalonia",))
        photos = self.out / "tauri/photos"
        photos.mkdir(parents=True)
        link(outside, photos / "sample-a.jpg.tmp")
        area.prepare(self.out)
        self.assertEqual(outside.read_bytes(), "残す".encode())
        self.assertEqual(len(list(photos.iterdir())), 3)

    def test_temporary_file_does_not_follow_hard_link(self):
        self.check_temporary_file(os.link)

    def test_temporary_file_does_not_follow_symbolic_link(self):
        self.check_temporary_file(lambda target, link: make_link(self, target, link))

    def test_raw_folder_is_only_read(self):
        folder = self.raw_folder(["_b.ARW", "A10.arw", "a2.ARW", "C.ARW", "x.jpg"])
        before = {p.name: (p.read_bytes(), p.stat().st_mtime_ns) for p in folder.iterdir()}
        area.prepare(self.out, raw_folder=folder)
        self.assertEqual(
            {p.name: (p.read_bytes(), p.stat().st_mtime_ns) for p in folder.iterdir()}, before)
        records_dir = self.out / "tauri/workspace/photos"
        names = [json.loads((records_dir / f"{i}.json").read_text(encoding="utf-8"))
                 ["source"]["file_name"] for i in (records.ID_A, records.ID_B)]
        self.assertEqual(names, ["A10.arw", "a2.ARW"])
        self.assertEqual(self.failures("initial"), [])
        # 写真の指定を変えたまま同じ場所に混ぜない
        with self.assertRaises(area.AreaError):
            area.prepare(self.out)

    def test_raw_folder_needs_three_photos(self):
        folder = self.raw_folder(["1.ARW", "2.ARW", "3.jpg"])
        with self.assertRaises(area.AreaError):
            area.prepare(self.out, raw_folder=folder)
        self.assertFalse(self.out.exists())

    def test_raw_folder_and_area_must_not_overlap(self):
        folder = self.raw_folder(["1.ARW", "2.ARW", "3.ARW"])
        for out in (folder, folder / "work", self.root):
            with self.assertRaises(area.AreaError):
                area.prepare(out, raw_folder=folder)
        self.assertEqual(len(list(folder.iterdir())), 3)


class CleanTest(AreaCase):
    def test_preview_then_delete_only_area(self):
        area.prepare(self.out)
        keep = self.root / "外のファイル.txt"
        keep.write_text("残す", encoding="utf-8")
        before = snapshot(self.root)
        self.assertEqual(run("clean", "--out", self.out)[0], 0)
        self.assertEqual(snapshot(self.root), before)
        self.assertEqual(run("clean", "--out", self.out, "--yes")[0], 0)
        self.assertFalse(self.out.exists())
        self.assertTrue(keep.exists())

    def assert_clean_refused(self):
        before, folders = snapshot(self.root), sorted(p for p in self.root.rglob("*") if p.is_dir())
        for options in ((), ("--yes",)):
            code, text = run("clean", "--out", self.out, *options)
            self.assertEqual(code, 2)
            self.assertIn("何も消していません", text)
            self.assertNotIn(str(self.root), text)
            self.assertEqual(snapshot(self.root), before)
            self.assertEqual(sorted(p for p in self.root.rglob("*") if p.is_dir()), folders)

    def test_any_unexpected_file_stops_everything(self):
        area.prepare(self.out)
        for name in ("original.ARW", "avalonia/photos/original.ARW", "tauri/photos/original.dng",
                     "avalonia/workspace/notes/sub/深い/original.NEF",
                     "avalonia/workspace/notes/自分のノート.md", "tauri/photos/other.jpg",
                     "avalonia/workspace/.apeiron/cache/写真.jpg", "拡張子なし",
                     "avalonia/search/original.ARW.tmp", "other/sample.md"):
            with self.subTest(name=name):
                path = self.out / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"")
                self.assert_clean_refused()
                path.unlink()
        self.assertEqual(run("clean", "--out", self.out, "--yes")[0], 0)
        self.assertFalse(self.out.exists())

    def test_expected_files_from_tools_and_apps_are_cleaned(self):
        area.prepare(self.out)
        for name in ("photos/sample-b2.jpg", "photos/sample-a.jpg.tmp",
                     "workspace/notes/external-refs.md", "search/memos-100k.sqlite3",
                     "search/memos-100k.sqlite3.tmp-journal",
                     "workspace/.apeiron/database/index.sqlite3-wal",
                     f"workspace/.apeiron/cache/{'0a' * 32}.jpg"):
            path = self.out / "avalonia" / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"x")
        self.assertEqual(run("clean", "--out", self.out, "--yes")[0], 0)
        self.assertFalse(self.out.exists())

    def test_generated_names_are_all_expected(self):
        for name in area.build_files(None):
            self.assertTrue(area._is_expected(f"tauri/{name}", True), name)

    def test_photos_are_unexpected_when_raw_folder_is_used(self):
        area.prepare(self.out, raw_folder=self.raw_folder(["1.ARW", "2.ARW", "3.ARW"]))
        photo = self.out / "avalonia/photos/sample-a.jpg"
        photo.parent.mkdir()
        photo.write_bytes(b"x")
        self.assert_clean_refused()

    def test_file_added_after_check_survives(self):
        area.prepare(self.out)
        late = self.out / "avalonia/photos/late.DNG"
        real = area._scan

        def scan_then_add(*args):
            result = real(*args)
            late.write_bytes(b"raw")
            return result

        with mock.patch.object(area, "_scan", scan_then_add):
            self.assertEqual(run("clean", "--out", self.out, "--yes")[0], 2)
        self.assertEqual(late.read_bytes(), b"raw")
        self.assertTrue((self.out / area.MARKER).exists())

    def check_link_stops_clean(self, name: str, to_folder: bool):
        area.prepare(self.out)
        outside = self.root / "outside"
        outside.mkdir()
        (outside / "sample.md").write_text("残す", encoding="utf-8")
        link = self.out / name
        link.unlink(missing_ok=True)
        make_link(self, outside if to_folder else outside / "sample.md", link)
        self.assert_clean_refused()
        self.assertTrue(link.is_symlink())
        self.assertEqual((outside / "sample.md").read_text(encoding="utf-8"), "残す")

    def test_folder_link_at_top_stops_clean(self):
        self.check_link_stops_clean("link", True)

    def test_folder_link_in_subfolder_stops_clean(self):
        self.check_link_stops_clean("avalonia/photos/link", True)

    def test_file_link_with_expected_name_stops_clean(self):
        self.check_link_stops_clean("avalonia/photos/sample-a.jpg", False)

    @unittest.skipUnless(os.name == "nt", "ジャンクションは Windows だけにある")
    def test_junction_stops_clean_and_is_not_followed(self):
        import _winapi
        area.prepare(self.out)
        outside = self.root / "outside"
        outside.mkdir()
        (outside / "keep.DNG").write_bytes(b"raw")
        _winapi.CreateJunction(str(outside), str(self.out / "avalonia/photos/junction"))
        self.assert_clean_refused()


class MakeLinkTest(unittest.TestCase):
    """権限不足だけを省略し、ほかの失敗は隠さないことを確かめる。"""

    def attempt(self, winerror):
        error = OSError("リンクを作れない")
        error.winerror = winerror
        with mock.patch.object(os, "symlink", side_effect=error):
            make_link(self, Path("a"), Path("b"))

    def test_only_missing_privilege_is_skipped(self):
        with self.assertRaisesRegex(unittest.SkipTest, "1314"):
            self.attempt(1314)
        for other in (None, 5, 183):
            with self.assertRaises(OSError):
                self.attempt(other)


class VerifyTest(AreaCase):
    def setUp(self):
        super().setUp()
        area.prepare(self.out, ("avalonia",))

    def edit_notes(self):
        for name in ("sample.md", "sample-crlf.md"):
            self.edit(f"workspace/notes/{name}", "光の入る範囲を変えた。", "窓側の光だけを残した。")

    def test_stages(self):
        self.assertIn("撮影メモ A", self.failures("p03"))
        self.edit(MEMO_A, "窓のひかり", "窓の光")
        self.assertEqual(self.failures("p03"), [])
        self.assertIn("少量データの検索", self.failures("initial"))
        self.assertEqual(self.failures("p05"), ["notes/sample.md", "notes/sample-crlf.md"])
        self.edit_notes()
        self.assertEqual(self.failures("p05"), [])

    def test_search_uses_edited_body_not_original(self):
        memo = records.build_memo("m", "写真A", "2027-01-01T14:30", "x.md", "窓のひかり\n")
        memo = records.read_memo(records.replace_memo_body(memo, "窓の光\n"))
        self.assertEqual(records.search_memos([memo], "光"), ["写真A"])
        self.assertEqual(records.search_memos([memo], "ひかり"), [])
        self.assertEqual(memo["original"], "窓のひかり\n")

    def test_detects_damage_outside_edited_paragraph(self):
        self.edit(MEMO_A, "窓のひかり", "窓の光")
        self.edit_notes()
        note = self.out / "avalonia/workspace/notes/sample.md"
        crlf = self.out / "avalonia/workspace/notes/sample-crlf.md"
        good, good_crlf = note.read_bytes(), crlf.read_bytes()
        for path, data in (
            (note, good.replace(b"[one, two]", b"[one,two]")),
            (note, good.replace("![[未対応の埋め込み]]\n".encode(), b"")),
            (note, good.replace(b"\n", b"\r\n")),
            (note, good + b"\n"),
            (crlf, good_crlf.replace(b"\r\n", b"\n")),
            (crlf, good_crlf.replace("残した。".encode(), "残した。\n追記".encode())),
        ):
            with self.subTest(data=data):
                note.write_bytes(good)
                crlf.write_bytes(good_crlf)
                path.write_bytes(data)
                self.assertEqual(self.failures("p05"), [f"notes/{path.name}"])

    def test_detects_lost_memo_fields(self):
        self.edit(MEMO_A, "窓のひかり", "窓の光")
        path = self.out / "avalonia" / MEMO_A
        good = path.read_bytes()
        for old, new in ((b"  labels: [one, two]\n", b""),
                         ('original: "窓のひかり'.encode(), 'original: "窓の光'.encode())):
            self.assertIn(old, good)
            path.write_bytes(good.replace(old, new))
            self.assertIn("撮影メモ A", self.failures("p03"))

    def test_detects_duplicate_memo(self):
        source = self.out / "avalonia" / MEMO_A
        source.with_name("copy.md").write_bytes(source.read_bytes())
        self.assertEqual(self.failures("initial"), ["少量データの検索"])


class ConflictTest(AreaCase):
    MEMOS, NOTES = "avalonia/workspace/memos", "avalonia/workspace/notes"

    def setUp(self):
        super().setUp()
        area.prepare(self.out, ("avalonia",))

    def add(self, folder: str, original: str, name: str) -> Path:
        path = self.out / folder / name
        path.write_bytes((self.out / folder / original).read_bytes().replace(
            "窓のひかり\n".encode(), "私的な編集内容の光\n".encode()))
        return path

    def test_names(self):
        cases = json.loads((area.SAMPLES / "conflict-cases.json").read_text(encoding="utf-8"))
        for case in cases["detect"]:
            with self.subTest(case=case):
                self.assertEqual(records.conflict_original(case["name"], set(case["names"])),
                                 case["original"])
        for case in cases["next"]:
            with self.subTest(case=case):
                self.assertEqual(records.next_conflict_name(case["original"], set(case["names"])),
                                 case["next"])

    def test_conflicts_are_reported_but_not_counted(self):
        memo = Path(MEMO_A).name
        stem = memo.removesuffix(".md")
        names = [f"{self.MEMOS}/{stem}.conflict-{n}.md" for n in (1, 2, 10)]
        for name in names:
            self.add(self.MEMOS, memo, Path(name).name)
        self.add(self.NOTES, "sample.md", "sample.conflict-1.md")
        names.append(f"{self.NOTES}/sample.conflict-1.md")
        self.assertEqual(self.failures("initial"), [])
        self.assertEqual(sorted(area.find_conflicts(self.out, "avalonia")), sorted(names))
        code, text = run("verify", "--out", self.out, "--candidate", "avalonia")
        self.assertEqual(code, 0)
        self.assertIn("競合ファイルが 4 件", text)
        self.assertNotIn("私的な", text)
        self.assertNotIn(str(self.root), text)

    def test_missing_or_broken_memo_is_still_found(self):
        memo = self.out / "avalonia" / MEMO_A
        self.add(self.MEMOS, memo.name, memo.stem + ".conflict-1.md")
        good = memo.read_bytes()
        memo.write_bytes(good[:40])
        self.assertEqual(self.failures("initial"), ["撮影メモ A", "少量データの検索"])
        memo.unlink()
        self.assertEqual(self.failures("initial"), ["撮影メモ A", "少量データの検索"])
        self.assertEqual(len(area.find_conflicts(self.out, "avalonia")), 1)

    def test_similar_names_are_counted_as_memos(self):
        memo = self.out / "avalonia" / MEMO_A
        for name in (memo.stem + ".conflict-01.md", memo.stem + "-conflict-1.md",
                     "other.conflict-1.md"):
            with self.subTest(name=name):
                path = self.add(self.MEMOS, memo.name, name)
                self.assertEqual(self.failures("initial"), ["少量データの検索"])
                self.assertEqual(area.find_conflicts(self.out, "avalonia"), [])
                path.unlink()

    def test_clean_keeps_everything_while_conflict_remains(self):
        for folder, original in ((self.MEMOS, Path(MEMO_A).name), (self.NOTES, "sample.md")):
            for suffix in (".conflict-1.md", ".conflict-2.md", ".conflict-1.md.tmp"):
                with self.subTest(folder=folder, suffix=suffix):
                    path = self.add(folder, original, original.removesuffix(".md") + suffix)
                    before = snapshot(self.root)
                    for options in ((), ("--yes",)):
                        code, text = run("clean", "--out", self.out, *options)
                        self.assertEqual(code, 2)
                        self.assertIn("何も消していません", text)
                        self.assertIn(path.name, text)
                        self.assertEqual("保存が競合" in text, not suffix.endswith(".tmp"))
                        self.assertNotIn("私的な", text)
                        self.assertNotIn(str(self.root), text)
                        self.assertEqual(snapshot(self.root), before)
                    path.unlink()
        self.assertEqual(run("clean", "--out", self.out, "--yes")[0], 0)


class OutsideTest(AreaCase):
    """リンクの先にある領域外のフォルダとファイルを、列挙も読み込みもせずに止まる。"""

    CONFLICT = "sample.conflict-1.md"

    def setUp(self):
        super().setUp()
        area.prepare(self.out)
        self.outside = self.root / "outside"

    def assert_stops(self, name: str) -> None:
        before = snapshot(self.root)
        with AccessLog(self.outside) as log:
            with self.assertRaises(area.AreaError):
                area.find_conflicts(self.out, "avalonia")
            for stage in area.STAGES:
                with self.assertRaises(area.AreaError):
                    area.verify(self.out, "avalonia", stage)
            results = [run(*command, "--out", self.out) for command in
                       (("verify",), ("clean",), ("clean", "--yes"))]
        self.assertEqual(log.found, [])
        for code, text in results:
            self.assertEqual(code, 2)
            self.assertIn(name or "リンク", text)
            self.assertNotIn(self.CONFLICT, text)
            self.assertNotIn(str(self.root), text)
        self.assertEqual(snapshot(self.root), before)

    def check_folder(self, name: str) -> None:
        link = self.out / name
        folder = name if name == ConflictTest.MEMOS else ConflictTest.NOTES
        (self.out / folder / self.CONFLICT).write_bytes("外の編集".encode())
        os.rename(link, self.outside)
        make_folder_link(self, self.outside, link)
        # 記録の仕組みが、リンク経由の列挙を見つけられることも確かめる
        with AccessLog(self.outside) as log:
            os.listdir(link)
        self.assertEqual(log.found, ["os.listdir"])
        self.assert_stops(name)
        self.assertTrue(link.is_symlink() or link.is_junction())

    def test_area_itself(self):
        self.check_folder("")
        with AccessLog(self.outside) as log, self.assertRaises(area.AreaError):
            area.prepare(self.out)
        self.assertEqual(log.found, [])

    def test_candidate(self):
        self.check_folder("avalonia")

    def test_workspace(self):
        self.check_folder("avalonia/workspace")

    def test_memos(self):
        self.check_folder(ConflictTest.MEMOS)

    def test_notes(self):
        self.check_folder(ConflictTest.NOTES)

    def test_files(self):
        self.outside.mkdir()
        for name in (f"avalonia/{MEMO_A}", f"{ConflictTest.MEMOS}/extra.md", area.MARKER):
            link, target = self.out / name, self.outside / "file"
            if link.exists():
                os.rename(link, target)
            else:
                target.write_bytes(b"x")
            make_link(self, target, link)
            self.assert_stops(name)
            link.unlink()
            os.rename(target, link)


class SearchTest(AreaCase):
    def test_build_verify_and_reuse(self):
        area.prepare(self.out)
        self.assertEqual(run("search-db", "--out", self.out)[0], 0)
        path = self.out / "tauri/search/memos-100k.sqlite3"
        before = path.read_bytes()
        code, text = run("search-db", "--out", self.out)
        self.assertEqual(code, 0)
        self.assertIn("作成済み", text)
        self.assertEqual(path.read_bytes(), before)
        self.assertEqual([r["count"] for r in search_db.verify(path)], [10000, 4000, 2000, 0])

        db = sqlite3.connect(path)
        db.execute("UPDATE memos SET body = replace(body, '光', '影') WHERE id = 0")
        db.commit()
        db.close()
        self.assertEqual(run("search-db", "--out", self.out, "--candidate", "tauri")[0], 2)

    def test_rules(self):
        self.assertEqual(search_db.body(0), "撮影メモ0光構図食後の")
        self.assertEqual(search_db.body(25), "撮影メモ25構図")
        self.assertEqual(search_db.body(99_999), "撮影メモ99999")
        ids = list(range(0, 100_000, 25))
        search_db.check_ids("構図", ids[::-1])
        for wrong in (ids[1:], ids[1:] + [1], ids[1:] + [25]):
            with self.assertRaises(search_db.SearchDataError):
                search_db.check_ids("構図", wrong)

    def test_check_ids_command(self):
        file = self.root / "ids.txt"
        file.write_text("\r\n".join(map(str, range(0, 100_000, 50))), encoding="utf-8-sig")
        self.assertEqual(run("check-ids", "--term", "食後の", "--file", file)[0], 0)
        self.assertEqual(run("check-ids", "--term", "光", "--file", file)[0], 2)


class SampleTest(unittest.TestCase):
    def test_note_is_the_agreed_sample(self):
        text = (area.SAMPLES / "note-sample.md").read_bytes()
        self.assertNotIn(b"\r", text)
        self.assertIn("\n![試験画像](../previews/sample.jpg)\n", text.decode())

    def test_preview_refs(self):
        cases = json.loads((area.SAMPLES / "preview-refs.json").read_text(encoding="utf-8"))
        for case in cases["cases"]:
            with self.subTest(ref=case["ref"]):
                self.assertEqual(records.preview_ref_allowed(case["ref"]), case["allow"])

    def test_ime_cases(self):
        data = json.loads((area.SAMPLES / "ime-cases.json").read_text(encoding="utf-8"))
        cases = data["cases"]
        self.assertEqual([c["id"] for c in cases], [f"IME{i:02}" for i in range(1, 11)])
        self.assertEqual(len({c["expected"] for c in cases}), 10)
        sheet = (area.SAMPLES.parents[2] / "docs/ime-check.md").read_text(encoding="utf-8")
        for case in cases:
            self.assertIn(f"| {case['id']} | {case['reading']} | {case['expected']} |", sheet)

    def test_sort_is_plain_byte_order(self):
        names = ["b.ARW", "A10.ARW", "a2.ARW", "写真.ARW", "_x.ARW", "a10.ARW"]
        self.assertEqual(sorted(names, key=records.sort_key),
                         ["A10.ARW", "a10.ARW", "a2.ARW", "b.ARW", "_x.ARW", "写真.ARW"])

    def test_jpeg_header(self):
        data = jpeg.sample_photo("C", (80, 130, 85), 1616, 1080, portrait=True)
        self.assertEqual((data[:2], data[-2:]), (b"\xff\xd8", b"\xff\xd9"))
        frame = data.index(b"\xff\xc0")
        self.assertEqual(data[frame + 5: frame + 9], (1080).to_bytes(2) + (1616).to_bytes(2))
        self.assertIn(b"Exif\x00\x00", data)


if __name__ == "__main__":
    unittest.main()
