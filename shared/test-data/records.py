"""試作用の記録形式の参照実装。形式の定義は shared/schema.md にある。

アプリに組み込むためのものではなく、生成と検証で同じ読み方をするために使う。
"""

from __future__ import annotations

import hashlib
import json
import posixpath
import re
import sqlite3
import urllib.parse

ID_A = "a0000000-0000-4000-8000-00000000000a"
ID_B = "b0000000-0000-4000-8000-00000000000b"


class RecordError(ValueError):
    """記録が schema.md の形式に合わない。"""


def sort_key(name: str) -> tuple[bytes, bytes]:
    """両候補共通の並び順。ASCII の英字だけ大文字とみなし、UTF-8 のバイト順で比べる。"""
    upper = "".join(c.upper() if "a" <= c <= "z" else c for c in name)
    return upper.encode("utf-8", "surrogatepass"), name.encode("utf-8", "surrogatepass")


def conflict_original(name: str, names: set[str]) -> str | None:
    """競合ファイルなら元のファイルの名前を返す。names は同じフォルダにある名前。

    元のファイルがない、番号の書き方が違うなど、少しでも規則と違えば通常のファイルとして扱う。
    """
    match = re.fullmatch(r"(.+)\.conflict-[1-9][0-9]*\.md", name)
    original = f"{match[1]}.md" if match else None
    return original if original in names else None


def next_conflict_name(original: str, names: set[str]) -> str:
    """1 から順に探した空き番号の名前。Windows に合わせ、大文字と小文字を区別しない。"""
    used = {name.casefold() for name in names}
    stem, number = original.removesuffix(".md"), 1
    while f"{stem}.conflict-{number}.md".casefold() in used:
        number += 1
    return f"{stem}.conflict-{number}.md"


def split_front_matter(data: bytes) -> tuple[bytes, bytes]:
    """先頭の付加情報（区切り行を含む）と本文に分ける。結合すると元のバイト列に戻る。"""
    match = re.match(rb"---\r?\n(?:.*?\r?\n)??---(?:\r?\n|\Z)", data, re.DOTALL)
    if not match:
        raise RecordError("先頭の付加情報（--- で囲まれた部分）が見つかりません")
    return data[: match.end()], data[match.end():]


def _field(front: bytes, key: str) -> str:
    found = re.findall(rb"^" + key.encode() + rb": (\".*\")\r?$", front, re.MULTILINE)
    if len(found) != 1:
        raise RecordError(f"項目 {key} がちょうど 1 つ必要です")
    try:
        return json.loads(found[0].decode("utf-8"))
    except ValueError as error:
        raise RecordError(f"項目 {key} を読み取れません") from error


def build_memo(memo_id: str, photo_id: str, recorded_at: str, source_name: str,
               original: str) -> bytes:
    def q(value: str) -> str:
        return json.dumps(value, ensure_ascii=False)

    digest = hashlib.sha256(original.encode("utf-8")).hexdigest()
    return (
        "---\n"
        f"id: {q(memo_id)}\n"
        f"kind: {q('shooting_memo')}\n"
        f"recorded_at: {q(recorded_at)}\n"
        f"photo_id: {q(photo_id)}\n"
        f"source_name: {q(source_name)}\n"
        f"original: {q(original)}\n"
        f"original_sha256: {q(digest)}\n"
        "future_field:\n"
        "  labels: [one, two]\n"
        "---\n"
        f"{original}"
    ).encode("utf-8")


def read_memo(data: bytes) -> dict[str, str]:
    front, body = split_front_matter(data)
    memo = {key: _field(front, key) for key in
            ("id", "kind", "recorded_at", "photo_id", "source_name", "original",
             "original_sha256")}
    if memo["kind"] != "shooting_memo":
        raise RecordError("撮影メモではありません")
    if hashlib.sha256(memo["original"].encode("utf-8")).hexdigest() != memo["original_sha256"]:
        raise RecordError("取り込み時の原文と照合値が一致しません")
    memo["body"] = body.decode("utf-8")
    return memo


def replace_memo_body(data: bytes, body: str) -> bytes:
    """本文だけを差し替える。付加情報はバイト単位で変えない。"""
    front, _ = split_front_matter(data)
    return front + body.encode("utf-8")


def search_memos(memos: list[dict[str, str]], term: str) -> list[str]:
    """ファイルから読んだメモで一時的な索引を作り、現在の本文に一致する写真 ID を返す。"""
    db = sqlite3.connect(":memory:")
    try:
        db.execute("CREATE TABLE memos (photo_id TEXT NOT NULL, body TEXT NOT NULL)")
        db.executemany("INSERT INTO memos VALUES (?, ?)",
                       [(m["photo_id"], m["body"]) for m in memos])
        rows = db.execute("SELECT photo_id FROM memos WHERE instr(body, ?) > 0 "
                          "ORDER BY photo_id", (term,))
        return [row[0] for row in rows]
    finally:
        db.close()


def edited_part(before: bytes, after: bytes, paragraph: bytes) -> bytes:
    """指定した段落の外がバイト単位で同じことを確かめ、編集後の段落を返す。"""
    if before.count(paragraph) != 1:
        raise RecordError("編集する段落が編集前の原文にちょうど 1 つ必要です")
    head, tail = before.split(paragraph)
    if len(after) < len(head) + len(tail) or not after.startswith(head) \
            or not after.endswith(tail):
        raise RecordError("編集した段落以外のバイト列が変わっています")
    middle = after[len(head): len(after) - len(tail)]
    if not middle.strip():
        raise RecordError("編集した段落が空になっています")
    bare_lf = len(re.findall(rb"(?<!\r)\n", middle))
    crlf = middle.count(b"\r\n")
    if (bare_lf and b"\r\n" in before) or (crlf and b"\r\n" not in before):
        raise RecordError("編集した段落の改行が元のノートの改行と違います")
    return middle


def preview_ref_allowed(ref: str) -> bool:
    """notes/ 直下のノートに書かれた画像参照を、文字列だけで判定する。

    アプリでは、これに加えてリンクやジャンクションを解決した実際の場所も確かめる。
    """
    path = urllib.parse.unquote(ref)
    if not path or any(c in path for c in "\\:\0") or path.startswith("/"):
        return False
    resolved = posixpath.normpath(posixpath.join("notes", path))
    return resolved.startswith("previews/")
