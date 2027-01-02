"""K01〜K05 の原稿・期待値と、専用の試験領域の試験。"""

import hashlib
import json
import os
import re
import subprocess
import sys
from pathlib import Path
from unittest import TestCase, main, mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))

import area
import k_area
import k_data
import records
import test_testdata as base  # 道具だけを使う。TestCase を名前で取り込むと二重に実行される

ROOT = Path(__file__).resolve().parents[3]
SHORT, LONG = (f"avalonia/{k_data.K04_NOTES[k]}" for k in ("short", "long"))


class DataTest(TestCase):
    def text(self, relative: str) -> str:
        return k_data.build_files()[relative].decode("utf-8")

    def states(self, prefix: str) -> dict[str, tuple[str, bytes]]:
        return {n: v for n, v in k_data.states().items() if n.startswith(prefix)}

    def test_k01_is_a_copy_of_the_p05_note(self):
        original = (area.SAMPLES / "note-sample.md").read_bytes()
        self.assertEqual(k_data.build_files()[k_data.K01_NOTE], original)
        cases = k_data.sample("k01-markdown")["cases"]
        self.assertEqual([c["id"] for c in cases], ["heading", "list", "strong"])
        for case in cases:
            name, data = k_data.states()[f"k01-{case['id']}"]
            self.assertEqual(name, k_data.K01_NOTE)
            # 入力した部分だけを取り除くと、元の原稿に戻る
            self.assertEqual(data.replace(case["inserted"].encode(), b"", 1), original)
            for item in case["preview"]:
                self.assertIn(item["text"], case["inserted"])

    def test_k02_links(self):
        data = k_data.sample("k02-links")
        source = self.text(k_data.K02_NOTE)
        front, _ = records.split_front_matter(source.encode())
        names = []
        for target in data["targets"]:
            note = self.text(k_data.NOTES + target["file"])
            self.assertIn(f'id: "{target["id"]}"\ntitle: "{target["title"]}"\n', note)
            self.assertTrue(target["id"].startswith(target["short_id"]))
            self.assertEqual(target["file"], f"{target['title']}_{target['short_id']}.md")
            self.assertIn(f'target_id: "{target["id"]}"'.encode(), front)
            names.append(target["file"].removesuffix(".md"))
            self.assertIn(f"[[{names[-1]}|", source)
        for case in data["filter"]:
            typed = case["typed"].removeprefix("[[")
            self.assertEqual(case["candidates"], [n for n in names if n.startswith(typed)])
        self.assertEqual([c["inserted"] for c in data["cases"]],
                         [f"[[{names[0]}]]", f"[[{names[1]}]]", "[[試験", "[[試験"])
        for name, (relative, after) in self.states("k02-").items():
            self.assertEqual(relative, k_data.K02_NOTE, name)
            self.assertTrue(after.startswith(front), name)
            self.assertIn("future_field:\n  labels: [one, two]\n".encode(), after)

    def test_k03_references(self):
        cases = k_data.sample("k03-images")["cases"]
        refs = re.findall(r"!\[[^\]]*\]\(([^)]+)\)", self.text(k_data.K03_NOTE))
        self.assertEqual(refs, [c["ref"] for c in cases])
        for case in cases:
            path = os.path.normpath(k_data.NOTES + case["ref"]).replace(os.sep, "/")
            exists, allowed = path in k_data.build_files(), records.preview_ref_allowed(case["ref"])
            self.assertEqual("outside" if not allowed else "show" if exists else "missing",
                             case["result"])
            self.assertEqual(exists, case["result"] != "missing")  # 範囲外の画像は実在する

    def test_k04_manuscripts(self):
        data = k_data.sample("k04-input")
        self.assertEqual([(m["manuscript"], m["characters"]) for m in data["manuscripts"]],
                         [("short", 300), ("long", 20_000)])
        for item in data["manuscripts"]:
            text = k_data.manuscript(item["manuscript"])
            self.assertEqual(hashlib.sha256(text.encode()).hexdigest(), item["sha256"])
            self.assertTrue(text.endswith("。\n"))
            self.assertNotIn("\r", text)
            self.assertIsNone(re.search(r"[\[\]!<>]", text))  # 画像もリンクもない
            paragraphs = text.removesuffix("\n").split("\n\n")
            self.assertEqual(len(paragraphs), item["paragraphs"])
            for number, paragraph in enumerate(paragraphs, 1):
                self.assertEqual(len(paragraph), 100)
                self.assertTrue(paragraph.startswith(f"{number:03} "))
            self.assertEqual(len(text.replace("\n", "")), item["characters"])
            self.assertNotIn(data["expected"], text)
            self.assertEqual([p["position"] for p in item["positions"]], list(k_data.POSITIONS))
            for place in item["positions"]:
                offset = place["offset"]
                self.assertEqual(offset, k_data.insertion_offset(item["manuscript"],
                                                                 place["position"]))
                self.assertEqual(text[:offset].count("\n\n") + 1, place["paragraph"])
                self.assertEqual(text[max(0, offset - 8):offset], place["before"])
                self.assertEqual(text[offset:offset + 8], place["after"])
                _, after = k_data.states()[f"k04-{item['manuscript']}-{place['position']}"]
                self.assertEqual(after.decode(), text[:offset] + data["expected"] + text[offset:])

    def test_k04_operations(self):
        steps = k_data.sample("k04-input")["steps"]
        self.assertEqual([s["action"] for s in steps], ["type", "convert", "move_clause", "cancel",
                                                       "type", "convert", "commit", "save"])
        measured = [s for s in steps if s["stage"]]
        self.assertEqual([(s["stage"], s["ops"]) for s in measured],
                         [("composing", [1, 20]), ("composing", [21, 40]), ("committed", [41, 41])])
        for step in measured[:2]:
            self.assertEqual(len(step["keys"]), step["ops"][1] - step["ops"][0] + 1)

    def test_k05_quotes(self):
        # 依頼書にある例
        text = "光\n\n> 影\n窓"
        self.assertEqual(k_data.quote_lines(text, 0, text.index("窓")), "> 光\n>\n> > 影\n窓")
        for bad in ((1, 1), (2, 1), (-1, 1), (0, 99)):
            with self.assertRaises(ValueError):
                k_data.quote_lines(text, *bad)
        data = k_data.sample("k05-quote")
        for case in data["cases"]:
            for newline, mark in k_data.NEWLINES.items():
                with self.subTest(case=case["id"], newline=newline):
                    original = data["text"] if case["trailing_newline"] \
                        else data["text"].removesuffix("\n")
                    start, end = case["start"], case["end"]
                    self.assertEqual(original[start:end], case["selected"])
                    relative, after = k_data.states()[f"k05-{case['id']}-{newline}"]
                    source = original.replace("\n", mark)
                    self.assertEqual(self.text(relative), source)
                    # CRLF でも、同じ文字を選べば同じ結果になる
                    start, end = (len(original[:n].replace("\n", mark)) for n in (start, end))
                    self.assertEqual(k_data.quote_lines(source, start, end).encode(), after)
                    if newline == "crlf":
                        self.assertNotRegex(after, rb"(?<!\r)\n")


class KAreaCase(base.AreaCase):
    def setUp(self):
        super().setUp()
        self.out = self.root / "work-k"
        k_area.prepare(self.out)

    def write_state(self, state: str, candidate: str = "avalonia") -> Path:
        relative, data = k_data.states()[state]
        path = self.out / candidate / relative
        path.write_bytes(data)
        return path

    def reset(self, *extra, manuscript="short", candidate="avalonia") -> tuple[int, str]:
        return base.run("k-reset", "--out", self.out, "--candidate", candidate,
                        "--manuscript", manuscript, *extra)

    def assert_reset_refused(self, *extra) -> str:
        before = base.snapshot(self.root)
        code, text = self.reset(*extra)
        self.assertEqual(code, 2, text)
        self.assertEqual(base.snapshot(self.root), before)
        self.assertNotIn(str(self.root), text)
        return text


class KAreaTest(KAreaCase):
    def test_same_separate_copies_and_repeatable(self):
        a, b = (base.snapshot(self.out / c) for c in area.CANDIDATES)
        self.assertEqual(a, b)
        again = self.root / "again"
        k_area.prepare(again)
        self.assertEqual(base.snapshot(again), base.snapshot(self.out))
        self.write_state("k01-list")
        before = base.snapshot(self.out)
        code, text = base.run("k-prepare", "--out", self.out)
        self.assertEqual(code, 0)
        self.assertIn("生成時から変更あり", text)
        self.assertEqual(base.snapshot(self.out), before)

    def test_every_state_can_be_verified(self):
        for state, (relative, data) in k_data.states().items():
            with self.subTest(state=state):
                path = self.write_state(state)
                self.assertTrue(all(ok for _, ok, _ in
                                    k_area.verify(self.out, "avalonia", [state])[0]))
                failed = [n for n, ok, _ in k_area.verify(self.out, "avalonia", [])[0] if not ok]
                self.assertEqual(failed, [relative])
                path.write_bytes(k_data.build_files()[relative])
        self.assertEqual(base.run("k-verify", "--out", self.out)[0], 0)

    def test_verify_options_and_damage(self):
        self.write_state("k01-list")
        self.write_state("k04-short-end")
        command = ("k-verify", "--out", self.out, "--candidate", "avalonia")
        self.assertEqual(base.run(*command, "--state", "k01-list",
                                  "--state", "k04-short-end")[0], 0)
        self.assertEqual(base.run(*command, "--state", "k01-list")[0], 1)
        self.assertEqual(base.run(*command, "--state", "k04-short-end",
                                  "--state", "k04-short-head")[0], 2)
        code, text = base.run(*command, "--state", "unknown")
        self.assertEqual(code, 2)
        self.assertIn("k05-paragraphs-crlf", text)
        (self.out / "avalonia" / k_data.K03_NOTE).unlink()
        (self.out / "avalonia/workspace/notes/自分のノート.md").write_bytes(b"x")
        code, text = base.run(*command)
        self.assertEqual(code, 1)
        self.assertIn("読み取れません", text)
        self.assertIn("自分のノート.md", text)

    def test_normal_and_k_areas_refuse_each_other(self):
        normal = self.root / "work"
        area.prepare(normal)
        before = base.snapshot(self.root)
        for command in (("prepare",), ("verify",), ("clean",), ("clean", "--yes")):
            self.assertEqual(base.run(*command, "--out", self.out)[0], 2, command)
            self.assertEqual(base.run("k-" + command[0], *command[1:], "--out", normal)[0], 2)
        self.assertEqual(base.run("k-reset", "--out", normal, "--candidate", "avalonia",
                                  "--manuscript", "short")[0], 2)
        self.assertEqual(base.run("k-prepare", "--out", normal / "k")[0], 2)
        self.assertEqual(base.snapshot(self.root), before)

    def test_normal_area_does_not_accept_k_names(self):
        normal = {*area.build_files(None)}
        for name in k_data.build_files():
            self.assertEqual(area._is_expected(f"avalonia/{name}", True), name in normal, name)

    def test_normal_commands_do_not_load_k(self):
        code = ("import sys; sys.path.insert(0, sys.argv[1]); import testdata; "
                "testdata.main(['prepare', '--out', sys.argv[2]]); "
                "sys.exit(any(n.startswith('k_') for n in sys.modules))")
        done = subprocess.run([sys.executable, "-c", code, str(area.SAMPLES.parent),
                               str(self.root / "work")], capture_output=True)
        self.assertEqual(done.returncode, 0, done.stderr)

    def test_old_version_is_refused_but_can_be_cleaned(self):
        marker = self.out / area.MARKER
        data = json.loads(marker.read_text(encoding="utf-8"))
        marker.write_text(json.dumps({**data, "source": "old"}), encoding="utf-8")
        self.assertEqual(base.run("k-prepare", "--out", self.out)[0], 2)
        self.assertEqual(base.run("k-verify", "--out", self.out)[0], 2)
        self.assertEqual(self.reset()[0], 2)
        self.assertEqual(base.run("k-clean", "--out", self.out, "--yes")[0], 0)


class KCleanTest(KAreaCase):
    def test_preview_then_delete(self):
        path = self.write_state("k01-list")
        database = self.out / "avalonia/workspace/.apeiron/database/index.sqlite3"
        database.parent.mkdir(parents=True)
        database.write_bytes(b"x")
        before = base.snapshot(self.root)
        code, text = base.run("k-clean", "--out", self.out)
        self.assertEqual(code, 0)
        self.assertIn(f"変わっています: avalonia/{k_data.K01_NOTE}", text)
        self.assertEqual(base.snapshot(self.root), before)
        self.assertTrue(path.exists())
        self.assertEqual(base.run("k-clean", "--out", self.out, "--yes")[0], 0)
        self.assertFalse(self.out.exists())

    def test_anything_unregistered_stops_everything(self):
        notes = "avalonia/workspace/notes/"
        for name in (notes + "自分のノート.md", notes + "k04-short.conflict-1.md",
                     notes + "k04-short.md.tmp", notes + "試験ノート_12345678.conflict-1.md",
                     notes + "sample.md", "tauri/photos/original.ARW", "k04-avalonia.csv",
                     "avalonia/search/memos-100k.sqlite3"):
            with self.subTest(name=name):
                path = self.out / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"x")
                before = base.snapshot(self.root)
                for options in ((), ("--yes",)):
                    code, text = base.run("k-clean", "--out", self.out, *options)
                    self.assertEqual(code, 2)
                    self.assertIn(path.name, text)
                    self.assertEqual("保存が競合" in text, ".conflict-" in name)
                    self.assertEqual(base.snapshot(self.root), before)
                path.unlink()

    def test_links_are_not_followed(self):
        outside = self.root / "outside"
        outside.mkdir()
        (outside / "keep.md").write_bytes(b"x")
        link = self.out / "tauri/workspace/notes/link"
        base.make_folder_link(self, outside, link)
        before = base.snapshot(outside)
        with base.AccessLog(outside) as log:
            for command in (("k-verify",), ("k-clean",), ("k-clean", "--yes")):
                self.assertEqual(base.run(*command, "--out", self.out)[0], 2)
            self.assertEqual(self.reset()[0], 2)
        self.assertEqual(log.found, [])
        self.assertEqual(base.snapshot(outside), before)
        self.assertTrue((self.out / SHORT).exists())


class KResetTest(KAreaCase):
    def test_only_the_target_is_restored(self):
        for candidate in area.CANDIDATES:
            for state in ("k01-list", "k04-short-middle", "k04-long-end"):
                self.write_state(state, candidate)
        conflict = self.out / "avalonia/workspace/notes/k04-long.conflict-1.md"
        conflict.write_bytes(b"x")
        (self.root / "k04-avalonia.csv").write_bytes(b"log")
        expected = base.snapshot(self.root)
        expected[f"work-k/{SHORT}"] = k_data.manuscript("short").encode()
        code, text = self.reset()
        self.assertEqual(code, 0, text)
        self.assertEqual(base.snapshot(self.root), expected)
        code, text = self.reset()
        self.assertEqual(code, 0)
        self.assertIn("何も書き込んでいません", text)
        self.assertEqual(base.snapshot(self.root), expected)

    def test_all_expected_results_can_be_reset(self):
        for kind in k_data.K04_NOTES:
            for position in k_data.POSITIONS:
                path = self.write_state(f"k04-{kind}-{position}")
                self.assertEqual(self.reset(manuscript=kind)[0], 0)
                self.assertEqual(path.read_bytes(), k_data.manuscript(kind).encode())

    def test_unknown_content_needs_keep(self):
        path = self.out / SHORT
        broken = path.read_bytes() + "欠落や重複のある結果".encode()
        path.write_bytes(broken)
        self.assertIn("--keep", self.assert_reset_refused())
        kept = self.root / "kept.md"
        for bad in (self.out / "kept.md", self.root / "nothing/kept.md"):
            self.assert_reset_refused("--keep", bad)
        kept.write_bytes(b"old")
        self.assert_reset_refused("--keep", kept)
        kept.unlink()
        self.assertEqual(self.reset("--keep", kept)[0], 0)
        self.assertEqual(kept.read_bytes(), broken)
        self.assertEqual(path.read_bytes(), k_data.manuscript("short").encode())

    def test_keep_refuses_every_test_area(self):
        """退避先が、通常・K 用・独自の --out のどの試験領域の中でも止まる。"""
        normal, other_k = self.root / "work", self.root / "独自の場所/k"
        custom = self.root / "独自の場所/normal"
        area.prepare(normal)
        area.prepare(custom)
        k_area.prepare(other_k)
        notes = "avalonia/workspace/notes"
        link = self.root / "link"
        base.make_folder_link(self, normal / notes, link)
        for state in ("k04-short-head", None):  # 期待値どおりの内容と、想定外の内容
            path = self.out / SHORT
            path.write_bytes(k_data.states()[state][1] if state else "想定外".encode())
            for folder in (self.out, normal, normal / notes, normal / "まだない", custom / notes,
                           other_k, other_k / notes, self.root / "なし/../work", link):
                with self.subTest(state=state, folder=folder):
                    self.assertIn("どの試験領域からも外", self.assert_reset_refused(
                        "--keep", folder / "saved.md"))
        self.assertEqual(base.run("clean", "--out", normal)[0], 0)
        kept = self.root / "独自の場所/saved.md"  # 領域の隣は、領域の外
        self.assertEqual(self.reset("--keep", kept)[0], 0)
        self.assertEqual(kept.read_bytes(), "想定外".encode())
        self.assertEqual((self.out / SHORT).read_bytes(), k_data.manuscript("short").encode())

    def test_remaining_files_stop_reset(self):
        self.write_state("k04-short-head")
        for name in ("k04-short.conflict-1.md", "k04-short.md.tmp"):
            path = self.out / "avalonia/workspace/notes" / name
            path.write_bytes(b"x")
            self.assertIn(name, self.assert_reset_refused())
            path.unlink()
        (self.out / SHORT).unlink()
        self.assertIn("見つかりません", self.assert_reset_refused())

    def test_failure_leaves_the_manuscript(self):
        self.write_state("k04-short-head")
        with mock.patch.object(k_area.os, "replace", side_effect=PermissionError(13, "使用中")):
            self.assert_reset_refused()

    def test_change_during_reset_is_kept(self):
        path = self.write_state("k04-short-head")
        real = Path.read_bytes
        calls = []

        def read(target):
            if target == path:
                calls.append(target)
                if len(calls) == 2:
                    path.write_bytes(b"later edit")
            return real(target)

        with mock.patch.object(Path, "read_bytes", read):
            code, text = self.reset()
        self.assertEqual(code, 2)
        self.assertIn("途中で原稿が変わりました", text)
        self.assertEqual(path.read_bytes(), b"later edit")
        self.assertFalse(path.with_name(path.name + ".tmp").exists())

    def test_linked_manuscript_is_not_written(self):
        path, outside = self.out / SHORT, self.root / "outside.md"
        os.rename(path, outside)
        base.make_link(self, outside, path)
        self.assert_reset_refused()


class KDocsTest(TestCase):
    def test_scenarios_and_sheet(self):
        text = (ROOT / "shared/scenarios/knowledge-work.md").read_text(encoding="utf-8")
        rows = [[c.strip() for c in line.strip("|").split("|")]
                for line in text.splitlines() if re.match(r"\| K\d\d \|", line)]
        self.assertEqual([r[0] for r in rows], [f"K{n:02}" for n in range(1, 6)])
        for row in rows:
            self.assertEqual(len(row), 7, row[0])
            self.assertTrue(all(row), row[0])

    def test_sheet_has_no_results_yet(self):
        text = (ROOT / "docs/k-check.md").read_text(encoding="utf-8")
        for number in range(1, 6):
            self.assertIn(f"| K{number:02}", text)
        self.assertNotRegex(text, r"\| (PASS|FAIL) \|")


if __name__ == "__main__":
    main()
