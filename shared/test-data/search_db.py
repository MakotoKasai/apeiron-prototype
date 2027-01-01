"""写真を使わない 10 万件の検索用 SQLite を作り、件数と ID 集合を照合する。"""

from __future__ import annotations

import hashlib
import json
import os
import sqlite3
import time
from pathlib import Path

TOTAL = 100_000
SUFFIXES = ((10, "光"), (25, "構図"), (50, "食後の"))
EXPECTED_FILE = Path(__file__).parent / "samples" / "search-expected.json"


class SearchDataError(ValueError):
    """検索用データが期待値と合わない。"""


def body(number: int) -> str:
    return f"撮影メモ{number}" + "".join(s for every, s in SUFFIXES if number % every == 0)


def load_expected() -> list[dict]:
    return json.loads(EXPECTED_FILE.read_text(encoding="utf-8"))["terms"]


def check_ids(term: str, ids: list[int]) -> None:
    """検索結果の ID が期待値と同じ集合かを確かめる。並び順は問わない。"""
    expected = {t["term"]: t for t in load_expected()}.get(term)
    if expected is None:
        raise SearchDataError(f"期待値のない検索語です: {term}")
    if len(ids) != expected["count"]:
        raise SearchDataError(f"「{term}」は {expected['count']} 件のはずが {len(ids)} 件です")
    digest = hashlib.sha256("".join(f"{i}\n" for i in sorted(ids)).encode()).hexdigest()
    if digest != expected["ids_sha256"]:
        raise SearchDataError(f"「{term}」は件数が合っていますが、ID の集合が違います")


def create(path: Path) -> float:
    """データベースを作る。途中で止まっても path には不完全なファイルを残さない。"""
    if path.exists():
        raise SearchDataError(f"既にあります: {path.name}")
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = path.with_name(path.name + ".tmp")
    temp.unlink(missing_ok=True)
    started = time.perf_counter()
    db = sqlite3.connect(temp)
    try:
        with db:
            db.execute("CREATE TABLE memos (id INTEGER PRIMARY KEY, body TEXT NOT NULL)")
            db.executemany("INSERT INTO memos VALUES (?, ?)",
                           ((i, body(i)) for i in range(TOTAL)))
    finally:
        db.close()
    os.rename(temp, path)
    return time.perf_counter() - started


def verify(path: Path) -> list[dict]:
    """全件の本文と、検索語ごとの件数・ID 集合を照合して結果を返す。"""
    if not path.is_file():
        raise SearchDataError(f"検索用データがありません: {path.name}")
    db = sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True)
    try:
        rows = db.execute("SELECT id, body FROM memos ORDER BY id").fetchall()
        if rows != [(i, body(i)) for i in range(TOTAL)]:
            raise SearchDataError("ID か本文が生成規則と一致しません")
        results = []
        for item in load_expected():
            started = time.perf_counter()
            ids = [r[0] for r in db.execute(
                "SELECT id FROM memos WHERE instr(body, ?) > 0", (item["term"],))]
            elapsed = (time.perf_counter() - started) * 1000
            check_ids(item["term"], ids)
            results.append({"term": item["term"], "count": len(ids), "query_ms": elapsed})
        return results
    except sqlite3.DatabaseError as error:
        raise SearchDataError(f"データベースを読み取れません: {error}") from error
    finally:
        db.close()
