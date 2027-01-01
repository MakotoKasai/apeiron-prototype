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
    "undrawn", "missing", "runs", "planned_runs", "missing_runs", "target") + tuple(
        c for c in CONDITIONS if c not in SPEC_COLUMNS)

# 測定計画（plan.csv）の列。runs と trials 以外は、計測ログの条件と照合する。
PLAN_KEYS = (
    "candidate", "scenario", "method", "drive", "phase", "os_cache", "prefetch",
    "cache_limit", "input_mode", "repeat_ms", "input_kind", "image_loading")
PLAN_COLUMNS = PLAN_KEYS + ("runs", "trials")
DEFAULT_PLAN = Path(__file__).parent / "plan.csv"
PHOTO_TRIALS = "photos-1"  # 写真を先頭から最後まで送る回数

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
    if row["phase"] == "redisplay" and row["os_cache"] != "warm":
        raise LogError("再表示（redisplay）の os_cache は warm だけを受け付けます。"
                       "warm に書き換えず、準備からその回を測り直してください")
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


def read_plan(text: str) -> list[dict[str, str]]:
    reader = csv.DictReader(io.StringIO(text))
    if tuple(reader.fieldnames or ()) != PLAN_COLUMNS:
        raise LogError("測定計画の列名か並び順が、決めた形式と違います")
    plan = []
    for row in reader:
        where = f"測定計画の {reader.line_num} 行目"
        if None in row or None in row.values():
            raise LogError(f"{where}: 列の数が違います")
        for column in PLAN_KEYS:
            value = row[column]
            if column == "scenario" and value not in METRICS:
                # 計測点が決まらないため、この列だけは * も使えない
                raise LogError(f"{where}: scenario は {' / '.join(METRICS)} の"
                               "どれかを指定してください（* は使えません）")
            if value == "*" or (column == "candidate" and value == "app"):
                continue
            if value not in CHOICES[column] if column in CHOICES else \
                    not re.fullmatch(PATTERNS[column], value):
                raise LogError(f"{where}: {column} の書き方が正しくありません")
        if not re.fullmatch(PATTERNS["run"], row["runs"]) or not (
                row["trials"] == PHOTO_TRIALS
                or re.fullmatch(PATTERNS["planned_trials"], row["trials"])):
            raise LogError(f"{where}: runs か trials の書き方が正しくありません")
        plan.append(row)
    return plan


def _differences(row: dict, item: dict[str, str]) -> list[str]:
    """計測ログの 1 行と計画で違う列。* は指定なし、app は 2 つの候補を表す。"""
    return [
        c for c in PLAN_KEYS
        if item[c] not in ("*", row[c])
        and not (c == "candidate" and item[c] == "app" and row[c] != "photo-mechanic")]


def _in_plan(row: dict, item: dict[str, str]) -> bool:
    return not _differences(row, item)


def _planned(row: dict, plan: list[dict[str, str]], photos: int | None) -> tuple[int, int]:
    """その条件で予定した run の数と、run 1 回あたりの試行数。"""
    found = [item for item in plan if _in_plan(row, item)]
    condition = " ".join(f"{c}={row[c]}" for c in PLAN_KEYS)
    if len(found) != 1:
        if found:
            raise LogError(f"測定計画に当てはまる条件が複数あります: {condition}")
        # 違う列がいちばん少ない計画と比べ、どこが違うかを示す
        near = min((item for item in plan if item["scenario"] == row["scenario"]),
                   key=lambda item: len(_differences(row, item)), default=None)
        reason = "この測定は計画にありません" if near is None else "、".join(
            f"{c} は {row[c]}（計画は {near[c]}）" for c in _differences(row, near))
        raise LogError(f"測定計画と条件が違います: {reason}。記録の条件: {condition}")
    runs, trials = int(found[0]["runs"]), found[0]["trials"]
    if trials == PHOTO_TRIALS:
        if photos is None:
            raise LogError("写真の枚数が必要です。--photos に測定した枚数を指定してください")
        return runs, photos - 1
    return runs, int(trials)


def unrecorded(rows: list[dict], plan: list[dict[str, str]]) -> list[str]:
    """ログにある候補について、計画にあって 1 件も記録がない条件を返す。"""
    result = []
    for candidate in sorted({r["candidate"] for r in rows}):
        for item in plan:
            # 候補の指定だけを先に比べ、対象外の候補の行は飛ばす
            if not _in_plan({**item, "candidate": candidate}, item):
                continue
            for metric in METRICS[item["scenario"]]:
                if not any(r["candidate"] == candidate and r["metric"] == metric
                           and _in_plan(r, item) for r in rows):
                    values = " ".join(f"{c}={item[c]}" for c in PLAN_KEYS[1:] if item[c] != "*")
                    result.append(f"{candidate} {metric} {values}")
    return result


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


def summarize(rows: list[dict], plan: list[dict[str, str]], photos: int | None = None,
              pool_runs: bool = False) -> list[dict[str, str]]:
    """条件ごとに集計する。まとめる場合は、計画にあって記録のない run も不足に数える。"""
    keys = tuple(c for c in CONDITIONS if not (pool_runs and c == "run"))
    groups: dict[tuple, list[dict]] = defaultdict(list)
    for row in rows:
        groups[tuple(row[c] for c in keys)].append(row)

    output = []
    for key in sorted(groups):
        group = groups[key]
        planned_runs, planned_trials = _planned(group[0], plan, photos)
        recorded = {int(row["run"]) for row in group}
        if max(recorded) > planned_runs:
            raise LogError(f"run {max(recorded)} は測定計画（{planned_runs} 回）にありません: "
                           f"{group[0]['scenario']} {group[0]['candidate']}")
        for row in group:
            if int(row["planned_trials"]) != planned_trials:
                raise LogError(f"planned_trials が測定計画の {planned_trials} 回と違います: "
                               f"{row['scenario']} {row['candidate']} run {row['run']}")
        # run ごとの集計では、その run だけを対象にする
        expected = set(range(1, planned_runs + 1)) if pool_runs else recorded
        values = [r["elapsed"] for r in group if r["elapsed"] is not None]
        undrawn = sum(r["status"] == "undrawn" for r in group)
        failed = sum(r["status"] == "failed" for r in group)
        missing = len(expected) * planned_trials - len(group)
        mid = median(values) if values else None
        p95 = percentile95(values) if values else None
        output.append({
            **{c: group[0][c] for c in CONDITIONS},
            "run": "all" if pool_runs else group[0]["run"],
            "runs": str(len(recorded)), "planned_runs": str(len(expected)),
            "missing_runs": " ".join(map(str, sorted(expected - recorded))),
            "attempts": str(len(group)), "valid": str(len(values)),
            "failed": str(failed), "undrawn": str(undrawn), "missing": str(missing),
            "median_ms": _format(mid), "p95_ms": _format(p95),
            "target": _target(group[0], mid, p95, undrawn + failed + missing),
        })
    return output


TYPING_CONDITIONS = tuple(
    (kind, loading) for kind in ("composing", "committed") for loading in ("no", "yes"))
# 4 条件をまとめて判定するとき、そろっていなければならない列
TYPING_SHARED = ("commit", "build", "os", "display_scale", "view_px", "end_event")


def typing_overall(summary: list[dict[str, str]], candidate: str,
                   data_origin: str) -> tuple[str, list[str]]:
    """まとめた集計から、B04 の 4 条件を通した判定と理由を返す。

    投入されたログだけの判定で、差し替える前の記録は分からない。最終判定は測定票で行う。
    """
    rows = [r for r in summary if r["scenario"] == "B04" and r["candidate"] == candidate
            and r["data_origin"] == data_origin]
    exceeded, gaps = [], []
    for kind, loading in TYPING_CONDITIONS:
        name = f"{kind}／画像読み込み {loading}"
        found = [r for r in rows if (r["input_kind"], r["image_loading"]) == (kind, loading)]
        if not found:
            gaps.append(f"{name}: 記録なし")
        elif len(found) > 1:
            gaps.append(f"{name}: 条件の違う記録が混ざっている")
        for row in found:
            if row["target"] == "not_met":
                exceeded.append(f"{name}: 95 パーセンタイル {row['p95_ms']} ms")
            elif row["target"] != "met":
                gaps.append(f"{name}: {row['target']}")
    mixed = [c for c in TYPING_SHARED if len({r[c] for r in rows}) > 1]
    if mixed:
        gaps.append("4 条件でそろっていない列: " + "・".join(mixed))
    result = "not_met" if exceeded else "incomplete" if gaps else "met"
    return result, exceeded + gaps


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
    parser.add_argument("--plan", type=Path, default=DEFAULT_PLAN,
                        help="測定計画（既定は benchmarks/plan.csv）")
    parser.add_argument("--photos", type=int, help="測定に使った写真の枚数。B03 で必要")
    parser.add_argument("--out", type=Path, help="保存先。既にあるファイルには上書きしない")
    args = parser.parse_args(argv)
    try:
        if args.photos is not None and args.photos < 2:
            raise LogError("--photos は 2 以上にしてください")
        try:
            plan = read_plan(args.plan.read_text(encoding="utf-8-sig"))
        except UnicodeDecodeError:
            raise LogError("測定計画の文字コードを UTF-8 にしてください") from None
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
        summary = summarize(merged, plan, args.photos, args.pool_runs)
        text = to_csv(summary)
        if args.out is None:
            sys.stdout.write(text)
        else:
            with args.out.open("x", encoding="utf-8", newline="") as file:
                file.write(text)
            print("集計を保存しました")
        # CSV に混ざらないよう、注意は標準エラーに出す
        for row in summary:
            if row["missing_runs"]:
                print(f"注意: run {row['missing_runs']} の記録がありません: "
                      f"{row['candidate']} {row['metric']} {row['drive']} {row['phase']} "
                      f"input_kind={row['input_kind']} image_loading={row['image_loading']}",
                      file=sys.stderr)
        if args.pool_runs:
            for candidate, origin in sorted({(r["candidate"], r["data_origin"]) for r in merged}):
                if candidate != "photo-mechanic":
                    result, reasons = typing_overall(summary, candidate, origin)
                    detail = f"（{'、'.join(reasons)}）" if reasons else ""
                    print(f"B04 の 4 条件を通した機械判定: {candidate} {origin} {result}{detail}。"
                          "最終判定は測定票で行う", file=sys.stderr)
        for condition in unrecorded(merged, plan):
            print(f"注意: 計画にあって記録がありません: {condition}", file=sys.stderr)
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
