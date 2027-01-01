"""計測ログを条件別に集計する。列の意味は benchmarks/README.md を参照。"""

from __future__ import annotations

import argparse
import csv
import io
import re
import sys
from collections import defaultdict
from decimal import Decimal, InvalidOperation
from pathlib import Path

# 集計の条件になる列。1 つでも違えば別の行に分ける。
CONDITIONS = (
    "data_origin", "candidate", "commit", "build", "os", "display_scale", "view_px",
    "drive", "phase", "os_cache", "run", "scenario", "metric", "method", "end_event",
    "prefetch", "cache_limit", "input_mode", "repeat_ms", "initial_delay_ms",
    "input_kind", "image_loading",
)
INPUT_COLUMNS = CONDITIONS + (
    "planned_trials", "trial", "status", "started_ms", "ended_ms", "frames", "fps")
# 先頭は実装仕様書 第 6 章の列順。続けて、条件を混ぜないために足した列を置く。
SPEC_COLUMNS = (
    "candidate", "commit", "os", "drive", "phase", "run", "scenario", "method",
    "prefetch", "cache_limit", "input_mode", "repeat_ms", "attempts", "valid", "failed",
    "median_ms", "p95_ms")
OUTPUT_COLUMNS = SPEC_COLUMNS + (
    "undrawn", "missing", "runs", "target") + tuple(
        c for c in CONDITIONS if c not in SPEC_COLUMNS)

METRICS = {
    "B01": ("first_response", "init_done"),
    "B02": ("first_photo", "operable", "all_loaded"),
    "B03": ("photo_drawn",),
    "B04": ("text_drawn",),
    "B05": ("query_done", "result_drawn"),
}
CHOICES = {
    "data_origin": ("synthetic", "measured"),
    "candidate": ("avalonia", "tauri", "photo-mechanic"),
    "build": ("release", "debug"),
    "drive": ("ssd", "hdd", "none"),
    "phase": ("initial", "redisplay"),
    "os_cache": ("after_reboot", "warm", "unknown"),
    "scenario": tuple(METRICS),
    "method": ("internal", "video"),
    "input_mode": ("auto", "hold", "single", "none"),
    "input_kind": ("composing", "committed", "none"),
    "image_loading": ("yes", "no"),
    "status": ("ok", "undrawn", "failed"),
}
PATTERNS = {
    "commit": r"[0-9a-f]{7,40}|none",
    # パスや個人名が紛れ込まないよう、版の表記に使う文字だけを許す
    "os": r"[A-Za-z]+ [0-9][A-Za-z0-9 .]{0,30}",
    "display_scale": r"[0-9]{2,3}",
    "view_px": r"[0-9]{2,5}x[0-9]{2,5}|none",
    "end_event": r"[a-z][a-z0-9_]{0,40}",
    "prefetch": r"[0-9]{1,2}|unknown",
    "cache_limit": r"[0-9]{1,3}|unknown",
    "repeat_ms": r"[0-9]{1,5}|none",
    "initial_delay_ms": r"[0-9]{1,5}|none",
    "run": r"[1-9][0-9]{0,2}",
    "planned_trials": r"[1-9][0-9]{0,5}",
    "trial": r"[1-9][0-9]{0,5}",
}


class LogError(ValueError):
    """計測ログを集計できない。"""


def _number(row: dict[str, str], column: str) -> Decimal:
    try:
        value = Decimal(row[column])
    except InvalidOperation:
        raise LogError(f"{column} が数値ではありません") from None
    if not value.is_finite() or value < 0:
        raise LogError(f"{column} は 0 以上の数値にしてください")
    return value


def _elapsed(row: dict[str, str]) -> Decimal | None:
    """1 回分の所要時間。描画されなかった回は None とし、0 とは扱わない。"""
    times = ("started_ms", "ended_ms")
    video = ("frames", "fps")
    used, unused = (video, times) if row["method"] == "video" else (times, video)
    if any(row[c] for c in unused):
        raise LogError(f"method={row['method']} では {'・'.join(unused)} を空にしてください")
    if row["status"] != "ok":
        if row["method"] == "internal" and row["ended_ms"]:
            raise LogError("描画されなかった回の ended_ms は空にしてください")
        return None
    first, second = (_number(row, c) for c in used)
    if row["method"] == "video":
        if second == 0:
            raise LogError("fps は 0 より大きくしてください")
        return first * 1000 / second
    if second < first:
        raise LogError("ended_ms が started_ms より前です")
    return second - first


def _check(row: dict[str, str]) -> None:
    for column, allowed in CHOICES.items():
        if row[column] not in allowed:
            raise LogError(f"{column} は {' / '.join(allowed)} のどれかにしてください")
    for column, pattern in PATTERNS.items():
        if not re.fullmatch(pattern, row[column]):
            raise LogError(f"{column} の書き方が正しくありません")
    if row["metric"] not in METRICS[row["scenario"]]:
        raise LogError(f"{row['scenario']} の metric は "
                       f"{' / '.join(METRICS[row['scenario']])} のどれかにしてください")
    if (row["scenario"] == "B04") == (row["input_kind"] == "none"):
        raise LogError("input_kind は B04 だけで composing か committed を指定してください")
    if row["candidate"] != "photo-mechanic" and row["commit"] == "none":
        raise LogError("候補の計測には commit が必要です")
    if row["input_mode"] in ("auto", "hold") and row["repeat_ms"] == "none":
        raise LogError("自動入力と長押しには repeat_ms が必要です")
    if row["input_mode"] == "hold" and row["initial_delay_ms"] == "none":
        raise LogError("長押しには initial_delay_ms が必要です")
    if int(row["trial"]) > int(row["planned_trials"]):
        raise LogError("trial が planned_trials を超えています")


def read_log(text: str) -> list[dict]:
    reader = csv.DictReader(io.StringIO(text), strict=True)
    if tuple(reader.fieldnames or ()) != INPUT_COLUMNS:
        raise LogError("1 行目の列名か並び順が、決めた形式と違います")
    rows, seen = [], set()
    try:
        for row in reader:
            try:
                if None in row or None in row.values():
                    raise LogError("列の数が違います")
                _check(row)
                key = tuple(row[c] for c in CONDITIONS) + (row["trial"],)
                if key in seen:
                    raise LogError("同じ条件・同じ番号の試行が重複しています")
                seen.add(key)
                rows.append({**row, "elapsed": _elapsed(row)})
            except LogError as error:
                raise LogError(f"{reader.line_num} 行目: {error}") from None
    except csv.Error:
        raise LogError(f"{reader.line_num} 行目: CSV として読み取れません") from None
    return rows


def median(values: list[Decimal]) -> Decimal:
    ordered, middle = sorted(values), len(values) // 2
    if len(ordered) % 2:
        return ordered[middle]
    return (ordered[middle - 1] + ordered[middle]) / 2


def percentile95(values: list[Decimal]) -> Decimal:
    """昇順の ceil(0.95 × 件数) 番目。整数だけで計算し、丸め誤差を避ける。"""
    return sorted(values)[(95 * len(values) + 99) // 100 - 1]


def _target(row: dict[str, str], mid: Decimal | None, p95: Decimal | None,
            gaps: int) -> str:
    """応答目標の達否。採用の必須条件ではない。"""
    if row["candidate"] == "photo-mechanic" or row["metric"] not in ("photo_drawn", "text_drawn"):
        return ""
    if mid is None or p95 is None:
        return "not_measurable"
    if row["metric"] == "text_drawn":
        within = p95 <= 100
    else:
        within = mid <= 100 and p95 <= 300
    if not within:
        return "not_met"
    return "incomplete" if gaps else "met"


def _format(value: Decimal | None) -> str:
    if value is None:
        return ""
    text = f"{value:.3f}"
    return text.rstrip("0").rstrip(".")


def summarize(rows: list[dict], pool_runs: bool = False) -> list[dict[str, str]]:
    keys = tuple(c for c in CONDITIONS if not (pool_runs and c == "run"))
    groups: dict[tuple, list[dict]] = defaultdict(list)
    for row in rows:
        groups[tuple(row[c] for c in keys)].append(row)

    output = []
    for key in sorted(groups):
        group = groups[key]
        planned: dict[str, str] = {}
        for row in group:
            if planned.setdefault(row["run"], row["planned_trials"]) != row["planned_trials"]:
                raise LogError("同じ条件・同じ run の中で planned_trials が食い違っています")
        values = [r["elapsed"] for r in group if r["elapsed"] is not None]
        undrawn = sum(r["status"] == "undrawn" for r in group)
        failed = sum(r["status"] == "failed" for r in group)
        missing = sum(map(int, planned.values())) - len(group)
        mid = median(values) if values else None
        p95 = percentile95(values) if values else None
        output.append({
            **{c: group[0][c] for c in CONDITIONS},
            "run": "all" if pool_runs else group[0]["run"],
            "runs": str(len(planned)),
            "attempts": str(len(group)), "valid": str(len(values)),
            "failed": str(failed), "undrawn": str(undrawn), "missing": str(missing),
            "median_ms": _format(mid), "p95_ms": _format(p95),
            "target": _target(group[0], mid, p95, undrawn + failed + missing),
        })
    return output


def to_csv(rows: list[dict[str, str]]) -> str:
    buffer = io.StringIO()
    writer = csv.DictWriter(buffer, OUTPUT_COLUMNS, lineterminator="\n")
    writer.writeheader()
    writer.writerows(rows)
    return buffer.getvalue()


def main(argv: list[str] | None = None) -> int:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure") and not stream.isatty():
            stream.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description="計測ログを条件別に集計する")
    parser.add_argument("logs", type=Path, nargs="+")
    parser.add_argument("--pool-runs", action="store_true",
                        help="同じ条件の run をまとめ、全試行で集計する")
    parser.add_argument("--out", type=Path, help="保存先。既にあるファイルには上書きしない")
    args = parser.parse_args(argv)
    try:
        # 複数のログに分かれていても、重複した試行を見つけられるようにまとめて調べる
        merged: list[dict] = []
        seen: set[tuple] = set()
        for number, path in enumerate(args.logs, 1):
            try:
                rows = read_log(path.read_text(encoding="utf-8-sig"))
            except UnicodeDecodeError:
                raise LogError(f"{number} 番目のログ: 文字コードを UTF-8 にしてください") from None
            except LogError as error:
                raise LogError(f"{number} 番目のログ: {error}") from None
            for row in rows:
                key = tuple(row[c] for c in CONDITIONS) + (row["trial"],)
                if key in seen:
                    raise LogError(f"{number} 番目のログに、前のログと同じ試行があります")
                seen.add(key)
            merged += rows
        text = to_csv(summarize(merged, args.pool_runs))
        if args.out is None:
            sys.stdout.write(text)
        else:
            with args.out.open("x", encoding="utf-8", newline="") as file:
                file.write(text)
            print("集計を保存しました")
        return 0
    except LogError as error:
        print(f"中止: {error}", file=sys.stderr)
    except FileExistsError:
        print("中止: 保存先に同じ名前のファイルがあります。別の名前を指定してください。",
              file=sys.stderr)
    except OSError as error:
        print(f"中止: ファイルを読み書きできません（{error.strerror}）", file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main())
