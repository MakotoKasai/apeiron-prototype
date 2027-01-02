"""K01〜K05 専用の試験領域。通常の試験領域とは目印で区別し、互いに触れない。"""

from __future__ import annotations

import os
import re
from pathlib import Path

import area
import k_data
from area import AreaError

SOURCE = "k01-k05 v1"  # 原稿の内容を変えたら上げる。古い領域と混ざらない


def _is_expected(relative: str, _: bool) -> bool:
    """片付けで消してよい名前か。編集内容かもしれない一時ファイル（.tmp）は含めない。"""
    if relative in (area.MARKER, area.MARKER + ".tmp"):
        return True
    candidate, _, inside = relative.partition("/")
    return candidate in area.CANDIDATES and (
        inside in k_data.build_files()
        or any(re.fullmatch(pattern, inside) for pattern in area.EXPECTED_PATTERNS
               if pattern.startswith(r"workspace/\.apeiron/")))


KIND = area.Kind("apeiron-prototype-k-test-area", _is_expected, frozenset(k_data.build_files()))


def _inside_area(path: Path) -> bool:
    """path の上のどこかに試験領域の目印があるか。通常・K 用の別も、場所も問わない。"""
    return any(os.path.lexists(parent / area.MARKER) for parent in path.resolve().parents)


def prepare(out: Path, candidates: tuple[str, ...] = area.CANDIDATES
            ) -> dict[str, dict[str, list[str]]]:
    if _inside_area(out):
        raise AreaError("ほかの試験領域の中には作れません。別の --out を指定してください。")
    return area.write_area(out, candidates, k_data.build_files(), SOURCE, KIND)


def _require(out: Path, candidate: str) -> list[str]:
    """リンクがなく、候補の用意が済んだ K の領域かを確かめ、ファイル名をすべて返す。"""
    names = area.scan_without_links(out, KIND)
    marker = area.require_area(out, KIND)
    if marker["source"] != SOURCE:
        raise AreaError("別の版の道具で作った K の試験領域です。k-clean で片付けるか、"
                        "別の --out を指定してください。")
    if candidate not in marker["complete"]:
        raise AreaError(f"{candidate} の K の試験データがありません。"
                        "先に k-prepare を実行してください。")
    return names


def verify(out: Path, candidate: str, states: list[str]
           ) -> tuple[list[tuple[str, bool, str]], list[str]]:
    """全ファイルをバイト単位で照合し、（結果の一覧, 想定外のファイル名）を返す。

    states に挙げた操作のファイルだけは、操作後の期待値と比べる。
    """
    names = _require(out, candidate)
    changed: dict[str, bytes] = {}
    for state in states:
        if state not in k_data.states():
            raise AreaError("--state の名前が違います。次のどれかを指定してください:\n  "
                            + "\n  ".join(k_data.states()))
        relative, data = k_data.states()[state]
        if relative in changed:
            raise AreaError("同じ原稿を変える状態を 2 つ指定しています。1 つずつ照合してください: "
                            + Path(relative).name)
        changed[relative] = data
    results = []
    for relative, initial in k_data.build_files().items():
        try:
            same = (out / candidate / relative).read_bytes() == changed.get(relative, initial)
            detail = ("一致" if same else "操作後の期待値と違います" if relative in changed
                      else "生成時の内容から変わっています")
        except OSError:
            same, detail = False, "ファイルを読み取れません"
        results.append((relative + ("（操作後）" if relative in changed else ""), same, detail))
    extra = [n for n in names if n.startswith(f"{candidate}/") and not _is_expected(n, False)]
    return results, extra


def changed_files(out: Path) -> list[str]:
    """片付けると編集内容が消えるファイル。clean の点検が済んだ後に使う。"""
    return [f"{candidate}/{relative}" for candidate in area.CANDIDATES
            for relative, data in k_data.build_files().items()
            if (path := out / candidate / relative).is_file() and path.read_bytes() != data]


def clean(out: Path, execute: bool) -> list[str]:
    return area.clean(out, execute, KIND)


def reset(out: Path, candidate: str, kind: str, keep: Path | None = None) -> str:
    """K04 の作業用原稿 1 つだけを生成時の内容に戻す。

    今の内容が、生成時とも操作後の期待値とも違えば止まる。keep があれば、その内容を
    新しいファイルに残してから戻す。ほかのファイルには書き込まない。
    """
    names = _require(out, candidate)
    relative = k_data.K04_NOTES[kind]
    path = out / candidate / relative
    initial = k_data.build_files()[relative]
    if f"{candidate}/{relative}" not in names:
        raise AreaError(f"{path.name} が見つかりません。何も変更していません。"
                        "残したいものを移し、k-clean と k-prepare で作り直してください。")
    temp = path.with_name(path.name + ".tmp")
    remaining = [n for n in area.find_conflicts(out, candidate, KIND)
                 if Path(n).name.startswith(path.stem + ".conflict-")]
    remaining += [n for n in names if n == f"{candidate}/{relative}.tmp"]
    if remaining:
        raise AreaError("この原稿の競合ファイルか一時ファイルが残っています。何も変更していません。"
                        "試験領域の外へ移してからやり直してください。"
                        + "".join(f"\n  {name}" for name in remaining))
    if keep is not None and _inside_area(keep):
        raise AreaError("--keep には、どの試験領域からも外にある新しいファイルを指定してください。"
                        "何も変更していません。")

    current = path.read_bytes()
    if current == initial:
        return "既に最初の内容です。何も書き込んでいません"
    known = any(current == data for name, data in k_data.states().values() if name == relative)
    if keep is None and not known:
        raise AreaError(f"{path.name} の内容が、操作後の期待値と違います。何も変更していません。"
                        "内容を残して初期化するには、--keep で試験領域の外の新しいファイルを"
                        "指定してください。")
    if keep is not None:
        try:
            with keep.open("xb") as file:
                file.write(current)
        except FileExistsError:
            raise AreaError("--keep と同じ名前のファイルがあります。何も変更していません。"
                            "別の名前を指定してください。") from None
        if keep.read_bytes() != current:
            raise AreaError("--keep に内容を残せませんでした。原稿は変更していません。")

    with temp.open("xb") as file:
        file.write(initial)
    try:
        if path.read_bytes() != current:
            raise AreaError("初期化の途中で原稿が変わりました。原稿は変更していません。"
                            "試作アプリで原稿を閉じてからやり直してください。")
        os.replace(temp, path)
    finally:
        temp.unlink(missing_ok=True)
    return "最初の内容に戻しました"
