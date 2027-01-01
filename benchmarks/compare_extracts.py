"""両候補が同じ埋め込み JPEG を取り出したかを、計測の前に照合する。

入力は候補ごとの CSV（列: index,status,width,height,sha256）。写真の名前は扱わない。
"""

from __future__ import annotations

import argparse
import csv
import re
import sys
from pathlib import Path

COLUMNS = ("index", "status", "width", "height", "sha256")
EXPECTED_SIZE = ("1616", "1080")


class ExtractError(ValueError):
    """抽出結果の一覧を読み取れない。"""


def read(path: Path) -> dict[int, dict[str, str]]:
    with path.open(encoding="utf-8-sig", newline="") as file:
        reader = csv.DictReader(file)
        if tuple(reader.fieldnames or ()) != COLUMNS:
            raise ExtractError("1 行目の列名か並び順が、決めた形式と違います")
        rows: dict[int, dict[str, str]] = {}
        for row in reader:
            where = f"{reader.line_num} 行目"
            if None in row or None in row.values() or not re.fullmatch(r"[1-9][0-9]*", row["index"]):
                raise ExtractError(f"{where}: 列の数か index が正しくありません")
            index = int(row["index"])
            if index in rows:
                raise ExtractError(f"{where}: index が重複しています")
            if row["status"] == "ok":
                if not re.fullmatch(r"[0-9a-f]{64}", row["sha256"]):
                    raise ExtractError(f"{where}: sha256 が正しくありません")
            elif row["status"] != "missing" or row["width"] or row["height"] or row["sha256"]:
                raise ExtractError(f"{where}: status は ok か missing。missing では残りを空にする")
            rows[index] = row
    if sorted(rows) != list(range(1, len(rows) + 1)) or not rows:
        raise ExtractError("index は 1 からの連番にしてください")
    return rows


def compare(a: dict[int, dict[str, str]], b: dict[int, dict[str, str]]) -> dict[str, list[int]]:
    if len(a) != len(b):
        raise ExtractError(f"写真の枚数が違います（{len(a)} 枚と {len(b)} 枚）")
    result: dict[str, list[int]] = {"match": [], "different": [], "size": [], "missing": []}
    for index in a:
        x, y = a[index], b[index]
        if "missing" in (x["status"], y["status"]):
            kind = "missing"
        elif x["sha256"] != y["sha256"]:
            kind = "different"
        elif {(r["width"], r["height"]) for r in (x, y)} != {EXPECTED_SIZE}:
            kind = "size"
        else:
            kind = "match"
        result[kind].append(index)
    return result


def main(argv: list[str] | None = None) -> int:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure") and not stream.isatty():
            stream.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description="両候補の抽出結果を照合する")
    parser.add_argument("avalonia", type=Path)
    parser.add_argument("tauri", type=Path)
    args = parser.parse_args(argv)
    try:
        result = compare(read(args.avalonia), read(args.tauri))
    except ExtractError as error:
        print(f"中止: {error}", file=sys.stderr)
        return 2
    except (OSError, UnicodeDecodeError):
        print("中止: 抽出結果の一覧を読み取れません", file=sys.stderr)
        return 2
    labels = {"match": "一致", "different": "内容が違う",
              "size": "1616x1080 ではない", "missing": "該当する画像なし"}
    for kind, indexes in result.items():
        numbers = "" if kind == "match" or not indexes else \
            "（並び順の番号: " + ", ".join(map(str, indexes)) + "）"
        print(f"{labels[kind]}: {len(indexes)} 枚{numbers}")
    if any(result[k] for k in ("different", "size", "missing")):
        print("条件がそろっていないため、このまま速度を比べないでください")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
