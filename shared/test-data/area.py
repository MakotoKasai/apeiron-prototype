"""試験領域の作成・照合・片付け。

書き込みと削除は、この道具が作った目印のある試験領域の中だけで行う。
"""

from __future__ import annotations

import json
import os
import re
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path

import jpeg
import records

CANDIDATES = ("avalonia", "tauri")
MARKER = ".apeiron-test-area.json"
MARKER_KIND = "apeiron-prototype-test-area"
FORMAT = 1
SAMPLES = Path(__file__).parent / "samples"
NOTE_PARAGRAPH = "光の入る範囲を変えた。".encode("utf-8")
MEMO_BEFORE, MEMO_AFTER = "窓のひかり\n", "窓の光\n"
SAMPLE_PHOTOS = (
    ("sample-a.jpg", "A", (70, 110, 150), False),
    ("sample-b.jpg", "B", (150, 95, 60), False),
    ("sample-c.jpg", "C", (80, 130, 85), True),
)
RAW_SUFFIX = ".arw"

# 片付けで消してよいファイル。候補のフォルダから見た相対パスで、shared/schema.md と対応する。
EXPECTED_FILES = frozenset({
    *(f"photos/{name}" for name, *_ in SAMPLE_PHOTOS),
    "photos/sample-b2.jpg",  # P01 で加える壊れた画像
    f"workspace/photos/{records.ID_A}.json",
    f"workspace/photos/{records.ID_B}.json",
    "workspace/memos/20270101_1430_a1000000.md",
    "workspace/memos/20270101_1432_b1000000.md",
    "workspace/notes/sample.md",
    "workspace/notes/sample-crlf.md",
    "workspace/notes/external-refs.md",  # G05 で加えるノート
    "workspace/previews/sample.jpg",
    "faults/broken.jpg",
    "faults/external-refs.md",
})
EXPECTED_PATTERNS = (
    r"search/memos-100k\.sqlite3(\.tmp)?(-journal|-wal|-shm)?",
    r"workspace/\.apeiron/database/index\.sqlite3(\.tmp)?(-journal|-wal|-shm)?",
    r"workspace/\.apeiron/cache/[0-9a-f]{64}\.jpg(\.tmp)?",
)


class AreaError(Exception):
    """利用者に原因とやり直し方を伝えるための失敗。"""


# ---- 生成する内容 ---------------------------------------------------------

def _photo_record(photo_id: str, folder: str, name: str, size: int) -> bytes:
    record = {
        "id": photo_id,
        "source": {"folder": folder, "file_name": name, "size": size},
        "future_field": {"labels": ["one", "two"]},
    }
    return (json.dumps(record, ensure_ascii=False, indent=2) + "\n").encode("utf-8")


def pick_raw_photos(folder: Path) -> list[tuple[str, int]]:
    """実機用の撮影フォルダから、共通の並び順で先頭 3 枚の名前と大きさだけを読む。"""
    if not folder.is_dir():
        raise AreaError("撮影フォルダが見つかりません。--photos の場所を確かめてください。")
    files = [f for f in folder.iterdir() if f.suffix.lower() == RAW_SUFFIX and f.is_file()]
    if len(files) < 3:
        raise AreaError(f"RAW（{RAW_SUFFIX}）が {len(files)} 枚しかありません。"
                        "3 枚以上あるフォルダを指定してください。")
    files.sort(key=lambda f: records.sort_key(f.name))
    return [(f.name, f.stat().st_size) for f in files[:3]]


def build_files(raw_folder: Path | None) -> dict[str, bytes]:
    """候補 1 つ分の試験データを「相対パス → 内容」で返す。両候補で同じ内容になる。"""
    files: dict[str, bytes] = {}
    if raw_folder is None:
        for name, letter, color, portrait in SAMPLE_PHOTOS:
            files[f"photos/{name}"] = jpeg.sample_photo(letter, color, 1616, 1080, portrait)
        folder = "../photos"
        chosen = [(n.split("/")[1], len(d)) for n, d in files.items()]
    else:
        folder = str(raw_folder)
        chosen = pick_raw_photos(raw_folder)

    for photo_id, (name, size) in zip((records.ID_A, records.ID_B), chosen):
        files[f"workspace/photos/{photo_id}.json"] = _photo_record(photo_id, folder, name, size)
    files["workspace/memos/20270101_1430_a1000000.md"] = records.build_memo(
        "a1000000-0000-4000-8000-0000000000a1", records.ID_A, "2027-01-01T14:30",
        "sample-memo-a.md", MEMO_BEFORE)
    files["workspace/memos/20270101_1432_b1000000.md"] = records.build_memo(
        "b1000000-0000-4000-8000-0000000000b1", records.ID_B, "2027-01-01T14:32",
        "sample-memo-b.md", "構図を変える\n")

    note = (SAMPLES / "note-sample.md").read_bytes()
    files["workspace/notes/sample.md"] = note
    # 改行が CRLF で、末尾に改行がないノートも保てるかを見る。
    files["workspace/notes/sample-crlf.md"] = note.replace(b"\n", b"\r\n").removesuffix(b"\r\n")
    sample = jpeg.sample_photo("S", (120, 90, 130), 800, 600)
    files["workspace/previews/sample.jpg"] = sample
    files["faults/broken.jpg"] = sample[:60]  # 画像の大きさを読む前に途切れる
    files["faults/external-refs.md"] = (SAMPLES / "note-external-refs.md").read_bytes()
    return files


# ---- 試験領域 -------------------------------------------------------------

def _is_expected(relative: str, sample_photos: bool) -> bool:
    """この道具・共通シナリオ・試作アプリが作ると決めたファイルか。

    ここにない名前は、拡張子や置き場所にかかわらず想定外として扱う。
    """
    if relative in (MARKER, MARKER + ".tmp"):
        return True
    candidate, _, inside = relative.partition("/")
    if candidate not in CANDIDATES:
        return False
    if inside.startswith("photos/") and not sample_photos:
        return False
    return inside.removesuffix(".tmp") in EXPECTED_FILES or any(
        re.fullmatch(pattern, inside) for pattern in EXPECTED_PATTERNS)


@dataclass(frozen=True)
class Kind:
    """試験領域の種類。目印が違う領域には、書き込みも片付けもしない。"""

    marker: str
    expected: Callable[[str, bool], bool]  # 片付けで消してよい名前か
    records: frozenset[str]  # 元のファイルが失われても、競合ファイルを見分けるための名前


STANDARD = Kind(MARKER_KIND, _is_expected, EXPECTED_FILES)


def _is_link(path: Path) -> bool:
    return path.is_symlink() or path.is_junction()


def _refuse_linked_root(out: Path) -> None:
    """試験領域そのものか目印がリンクなら、中を見る前に止める。"""
    if _is_link(out):
        raise AreaError("--out がリンクのため中止しました。リンク先は調べていません。"
                        "リンクではない場所を指定してください。")
    if _is_link(out / MARKER):
        raise AreaError(f"{MARKER} がリンクのため中止しました。リンク先は調べていません。")


def _read_marker(out: Path, kind: Kind = STANDARD) -> dict | None:
    _refuse_linked_root(out)
    path = out / MARKER
    if not path.is_file():
        return None
    try:
        marker = json.loads(path.read_text(encoding="utf-8"))
    except ValueError as error:
        raise AreaError(f"{MARKER} を読み取れません。別の --out を指定してください。") from error
    if not isinstance(marker, dict) or marker.get("kind") != kind.marker:
        raise AreaError("この場所は試験領域ではありません。別の --out を指定してください。")
    if marker.get("format") != FORMAT:
        raise AreaError("別の版の道具で作った試験領域です。clean で片付けるか、"
                        "別の --out を指定してください。")
    return marker


def _write_atomic(path: Path, data: bytes) -> None:
    temp = path.with_name(path.name + ".tmp")
    # 残っていた一時ファイルがリンクでも、リンク先へは書かない
    temp.unlink(missing_ok=True)
    with temp.open("xb") as file:
        file.write(data)
    os.replace(temp, path)


def _write_marker(out: Path, marker: dict) -> None:
    text = json.dumps(marker, ensure_ascii=False, indent=2) + "\n"
    _write_atomic(out / MARKER, text.encode("utf-8"))


def require_area(out: Path, kind: Kind = STANDARD) -> dict:
    marker = _read_marker(out, kind)
    if marker is None:
        raise AreaError("試験領域がありません。先に prepare を実行してください。")
    return marker


def resolve_inside(out: Path, relative: str) -> Path:
    """リンクなどで試験領域の外へ出る書き込みを止める。"""
    path = out / relative
    if not path.resolve().is_relative_to(out.resolve()):
        raise AreaError(f"試験領域の外を指しているため中止しました: {relative}")
    return path


def _overlaps(a: Path, b: Path) -> bool:
    a, b = a.resolve(), b.resolve()
    return a.is_relative_to(b) or b.is_relative_to(a)


def prepare(out: Path, candidates: tuple[str, ...] = CANDIDATES,
            raw_folder: Path | None = None) -> dict[str, dict[str, list[str]]]:
    """試験データを用意する。用意が済んだ候補には二度と書き込まず、違いだけを報告する。"""
    if raw_folder is not None:
        raw_folder = raw_folder.resolve()
        if _overlaps(out, raw_folder):
            raise AreaError("試験領域と撮影フォルダは、互いに含まない別の場所にしてください。")
    files = build_files(raw_folder)
    source = "sample" if raw_folder is None else str(raw_folder)
    return write_area(out, candidates, files, source)


def write_area(out: Path, candidates: tuple[str, ...], files: dict[str, bytes], source: str,
               kind: Kind = STANDARD) -> dict[str, dict[str, list[str]]]:
    """目印と、候補ごとの files を書く。既にあるファイルには書き込まない。"""
    _refuse_linked_root(out)
    if out.exists() and not out.is_dir():
        raise AreaError("--out と同じ名前のファイルがあります。別の場所を指定してください。")
    marker = _read_marker(out, kind)
    if marker is None:
        if out.exists() and any(out.iterdir()):
            raise AreaError("--out に、この道具が作ったものではないファイルがあります。"
                            "何も変更していません。空の場所を指定してください。")
        out.mkdir(parents=True, exist_ok=True)
        marker = {"kind": kind.marker, "format": FORMAT, "source": source, "complete": []}
        _write_marker(out, marker)
    elif marker["source"] != source:
        raise AreaError("前回と写真の指定が違います。別の --out を指定するか、"
                        "clean で片付けてからやり直してください。")

    report = {}
    for candidate in candidates:
        result: dict[str, list[str]] = {"created": [], "same": [], "changed": [], "missing": []}
        complete = candidate in marker["complete"]
        for relative, data in files.items():
            path = resolve_inside(out, f"{candidate}/{relative}")
            if path.exists():
                same = path.is_file() and path.read_bytes() == data
                result["same" if same else "changed"].append(relative)
            elif complete:
                result["missing"].append(relative)
            else:
                path.parent.mkdir(parents=True, exist_ok=True)
                _write_atomic(path, data)
                result["created"].append(relative)
        if not complete:
            marker["complete"].append(candidate)
            _write_marker(out, marker)
        report[candidate] = result
    return report


def _scan(out: Path, sample_photos: bool, expected: Callable[[str, bool], bool] = _is_expected
          ) -> tuple[list[Path], list[Path], list[str], list[str]]:
    """（ファイル, フォルダ, 想定外のファイル名, リンク名）を返す。リンクはたどらない。"""
    files: list[Path] = []
    folders: list[Path] = []
    unexpected: list[str] = []
    links: list[str] = []

    def walk(folder: Path) -> None:
        with os.scandir(folder) as entries:
            for entry in sorted(entries, key=lambda e: e.name):
                path = Path(entry.path)
                relative = path.relative_to(out).as_posix()
                if entry.is_symlink() or entry.is_junction():
                    links.append(relative)
                elif entry.is_dir(follow_symlinks=False):
                    folders.append(path)
                    walk(path)
                elif entry.is_file(follow_symlinks=False) and expected(
                        relative, sample_photos):
                    files.append(path)
                else:
                    unexpected.append(relative)

    walk(out)
    return files, folders, unexpected, links


def scan_without_links(out: Path, kind: Kind = STANDARD) -> list[str]:
    """試験領域のファイル名をすべて返す。リンクが 1 件でもあれば、たどらずに止まる。"""
    marker = require_area(out, kind)
    files, _, unexpected, links = _scan(out, marker["source"] == "sample", kind.expected)
    if links:
        shown = "".join(f"\n  {name}" for name in links[:10])
        raise AreaError(f"試験領域にリンクが {len(links)} 件あるため中止しました。リンク先は"
                        f"調べていません。リンクを取り除いてからやり直してください。{shown}")
    return [path.relative_to(out).as_posix() for path in files] + unexpected


def find_conflicts(out: Path, candidate: str, kind: Kind = STANDARD) -> list[str]:
    """メモとノートのフォルダに残る競合ファイルを、out から見た名前で返す。"""
    return _pick_conflicts(scan_without_links(out, kind), candidate, kind.records)


def _pick_conflicts(found_names: list[str], candidate: str,
                    known: frozenset[str] = EXPECTED_FILES) -> list[str]:
    """点検済みの名前だけから競合ファイルを選ぶ。ファイルには触れない。"""
    found = []
    for folder in ("memos", "notes"):
        prefix = f"workspace/{folder}/"
        inside = f"{candidate}/{prefix}"
        # 元のファイルが失われていても見分けられるよう、生成する名前も元の候補にする
        files = {n.removeprefix(inside) for n in found_names
                 if n.startswith(inside) and "/" not in n.removeprefix(inside)}
        names = files | {n.removeprefix(prefix) for n in known if n.startswith(prefix)}
        found += [f"{inside}{name}" for name in sorted(files)
                  if records.conflict_original(name, names)]
    return found


def clean(out: Path, execute: bool, kind: Kind = STANDARD) -> list[str]:
    """目印のある試験領域だけを消す。execute が偽なら、対象を返すだけで何も消さない。

    想定外のファイルが 1 件でもあれば、何も消さずに止まる。
    """
    _refuse_linked_root(out)
    if not out.exists():
        return []
    if not (out / MARKER).is_file():
        raise AreaError("目印のない場所なので、何も消していません。")
    try:
        marker = json.loads((out / MARKER).read_text(encoding="utf-8"))
    except ValueError:
        marker = None
    if not isinstance(marker, dict) or marker.get("kind") != kind.marker:
        raise AreaError("試験領域の目印ではないため、何も消していません。")

    files, folders, unexpected, links = _scan(
        out, marker.get("source") == "sample", kind.expected)
    conflicts = [name for candidate in CANDIDATES
                 for name in _pick_conflicts(unexpected, candidate, kind.records)]
    unexpected = sorted(unexpected + links)
    if unexpected:
        shown = "".join(f"\n  {name}" for name in unexpected[:10])
        rest = f"\n  ほか {len(unexpected) - 10} 件" if len(unexpected) > 10 else ""
        guide = (f"\nこのうち {len(conflicts)} 件は、保存が競合したときの編集内容です。元のファイルと"
                 "見比べ、必要な内容を試験領域の外へ移してください。") if conflicts else ""
        raise AreaError(f"想定外のファイルかリンクが {len(unexpected)} 件あるため、何も消していません。"
                        f"別の場所へ移してからやり直してください。{shown}{rest}{guide}")
    if execute:
        # 点検したファイルだけを 1 件ずつ消し、フォルダは空のときだけ消す。点検の後に
        # 加わったファイルは消えない。途中で失敗してもやり直せるよう、目印は最後に消す。
        for path in files:
            if path.name != MARKER:
                path.unlink()
        for folder in reversed(folders):
            folder.rmdir()
        (out / MARKER).unlink()
        out.rmdir()
    return [path.relative_to(out).as_posix() for path in files]


# ---- 操作後の照合 ---------------------------------------------------------

STAGES = ("initial", "p03", "p05")


def verify(out: Path, candidate: str, stage: str) -> list[tuple[str, bool, str]]:
    """操作の段階ごとに記録を照合し、（項目, 合否, 説明）の一覧を返す。

    競合ファイルは検索と件数に含めない。残っているかは find_conflicts で別に調べる。
    試験領域にリンクがあれば、領域外を読まないよう、照合を始める前に止まる。
    """
    scan_without_links(out)
    marker = require_area(out)
    if candidate not in marker["complete"]:
        raise AreaError(f"{candidate} の試験データがありません。先に prepare を実行してください。")
    raw = None if marker["source"] == "sample" else Path(marker["source"])
    files = build_files(raw)
    base = out / candidate
    results: list[tuple[str, bool, str]] = []

    def check(name: str, action) -> None:
        try:
            results.append((name, True, action() or "一致"))
        except (records.RecordError, OSError, UnicodeDecodeError) as error:
            # OS の文言には端末のパスが入るので、そのまま出さない
            detail = ("ファイルを読み取れません" if isinstance(error, OSError) else str(error))
            results.append((name, False, detail))

    def unchanged(relative: str):
        def action() -> None:
            if (base / relative).read_bytes() != files[relative]:
                raise records.RecordError("生成時の内容から変わっています")
        return action

    memo_a, memo_b = [n for n in files if n.startswith("workspace/memos/")]
    edited_memo = stage != "initial"

    def check_memo_a() -> None:
        expected = files[memo_a]
        if edited_memo:
            expected = records.replace_memo_body(expected, MEMO_AFTER)
        actual = (base / memo_a).read_bytes()
        records.read_memo(actual)
        if actual != expected:
            raise records.RecordError("本文が期待と違うか、本文以外が変わっています")

    def check_search() -> str:
        conflicts = {out / name for name in find_conflicts(out, candidate)}
        memos = [records.read_memo(p.read_bytes())
                 for p in sorted((base / "workspace/memos").glob("*.md")) if p not in conflicts]
        if len(memos) != 2:
            raise records.RecordError(f"撮影メモは 2 件のはずが {len(memos)} 件です")
        a, b = [records.ID_A], [records.ID_B]
        expected = {"光": a if edited_memo else [], "ひかり": [] if edited_memo else a,
                    "構図": b}
        for term, ids in expected.items():
            if records.search_memos(memos, term) != ids:
                raise records.RecordError(f"「{term}」の検索結果が期待と違います")
        return "光・構図・ひかりの結果が期待どおり、写真 C はメモなし"

    def check_note(relative: str):
        def action() -> str:
            part = records.edited_part(files[relative], (base / relative).read_bytes(),
                                       NOTE_PARAGRAPH)
            if part == NOTE_PARAGRAPH:
                raise records.RecordError("段落が編集されていません")
            return "編集した段落以外はバイト単位で一致"
        return action

    check("撮影メモ A", check_memo_a)
    check("撮影メモ B", unchanged(memo_b))
    check("少量データの検索", check_search)
    for relative in files:
        if relative.startswith("workspace/notes/"):
            action = check_note(relative) if stage == "p05" else unchanged(relative)
            check(relative.removeprefix("workspace/"), action)
        elif relative.startswith(("photos/", "workspace/photos/", "workspace/previews/")):
            check(relative.removeprefix("workspace/") if raw is None or "json" not in relative
                  else "写真の情報", unchanged(relative))
    return results
