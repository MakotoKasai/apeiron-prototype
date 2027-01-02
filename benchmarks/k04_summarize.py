"""K04（長文の日本語入力）の計測ログを集計する。列の意味は benchmarks/k04/README.md を参照。

B 系の集計（summarize.py）とは列も決まりも違い、記録を混ぜない。
"""

from __future__ import annotations

import argparse
import csv
import io
import re
import sys
from collections import defaultdict
from decimal import Decimal
from pathlib import Path

# 候補の中で 1 つにそろっていなければならない条件
CONDITIONS = ("data_origin", "candidate", "commit", "build", "os", "ime", "display_scale",
              "interval_ms", "start_event", "end_event")
# 両候補の間でもそろえる条件。commit と end_event は候補ごとに違ってよい
SHARED = ("data_origin", "build", "os", "ime", "display_scale", "interval_ms", "start_event")
KEY = ("candidate", "manuscript", "position", "trial", "measurement", "op")
INPUT_COLUMNS = CONDITIONS + ("manuscript", "position", "trial", "measurement", "stage", "op",
                              "status", "reason", "response_ms")
STAGES = ("composing", "committed")
MANUSCRIPTS = ("short", "long")
POSITIONS = ("head", "middle", "end")
REASONS = ("not_recorded", "not_drawn", "wrong_text", "interrupted", "aborted")
CHOICES = {
    "data_origin": ("synthetic", "measured"),
    "candidate": ("avalonia", "tauri"),
    "build": ("release", "debug"),
    "manuscript": MANUSCRIPTS,
    "position": POSITIONS,
    "stage": STAGES,
    "status": ("ok", "missing"),
    "reason": ("none", *REASONS),
}
PATTERNS = {
    "commit": r"[0-9a-f]{7,40}",
    # パスや入力した文字が紛れ込まないよう、版の表記に使う文字だけを許す
    "os": r"[A-Za-z]+ [0-9][A-Za-z0-9 .]{0,30}",
    "ime": r"[A-Za-z][A-Za-z0-9 .]{0,40}",
    "display_scale": r"[0-9]{2,3}",
    "interval_ms": r"[1-9][0-9]{0,4}",
    "start_event": r"[a-z][a-z0-9_]{0,40}",
    "end_event": r"[a-z][a-z0-9_]{0,40}",
    "trial": r"[1-9][0-9]{0,2}",
    "measurement": r"initial|retest-[1-9][0-9]?",
    "op": r"[1-9][0-9]{0,3}",
}
PLAN_COLUMNS = ("manuscript", "position", "trials", "composing_ops", "committed_ops")
DEFAULT_PLAN = Path(__file__).parent / "k04/plan.csv"
# 実測で使える唯一の計画。plan.csv や --plan を書き換えても、実測の条件は変えられない
OFFICIAL_PLAN = {(m, p): {"trials": 3, "composing": 40, "committed": 1}
                 for m in MANUSCRIPTS for p in POSITIONS}
VALUE_COLUMNS = CONDITIONS + ("manuscript", "position", "trial", "stage", "value_ms", "source",
                              "initial", "retest")
SUMMARY_COLUMNS = CONDITIONS + ("manuscript", "stage", "head_ms", "middle_ms", "end_ms",
                                "valid", "planned", "median_ms", "max_ms", "state", "gaps")


class LogError(ValueError):
    """計測ログを集計できない。"""


def _read_csv(text: str, columns: tuple[str, ...], name: str):
    reader = csv.DictReader(io.StringIO(text), strict=True)
    try:
        if tuple(reader.fieldnames or ()) != columns:
            raise LogError(f"{name}の 1 行目の列名か並び順が、決めた形式と違います")
        for row in reader:
            if None in row or None in row.values():
                raise LogError(f"{name}の {reader.line_num} 行目: 列の数が違います")
            yield f"{name}の {reader.line_num} 行目", row
    except csv.Error:
        raise LogError(f"{name}の {reader.line_num} 行目: CSV として読み取れません") from None


def read_plan(text: str) -> dict[tuple[str, str], dict[str, int]]:
    """（原稿, 位置）→ 試行数と、段階ごとの対象打鍵の数。"""
    plan: dict[tuple[str, str], dict[str, int]] = {}
    for where, row in _read_csv(text, PLAN_COLUMNS, "測定計画"):
        key = row["manuscript"], row["position"]
        if key[0] not in MANUSCRIPTS or key[1] not in POSITIONS or key in plan:
            raise LogError(f"{where}: 原稿か位置が正しくないか、重複しています")
        numbers = [row[c] for c in PLAN_COLUMNS[2:]]
        if not all(re.fullmatch(r"[1-9][0-9]{0,2}", n) for n in numbers):
            raise LogError(f"{where}: 回数は 1 以上の整数にしてください")
        plan[key] = dict(zip(("trials", *STAGES), map(int, numbers)))
    if len(plan) != len(MANUSCRIPTS) * len(POSITIONS):
        raise LogError("測定計画には、2 つの原稿と 3 つの位置の全部が必要です")
    return plan


def _ops(planned: dict[str, int], stage: str) -> range:
    """段階ごとの対象打鍵の番号。変換中、確定時の順に 1 から通して数える。"""
    first = planned["composing"]
    return range(1, first + 1) if stage == "composing" else range(
        first + 1, first + planned["committed"] + 1)


def _require_official(plan: dict[tuple[str, str], dict[str, int]]) -> None:
    labels = {"trials": "試行数", "composing": "変換中の打鍵数", "committed": "確定時の打鍵数"}
    for (manuscript, position), official in OFFICIAL_PLAN.items():
        for name, number in official.items():
            found = plan[manuscript, position][name]
            if found != number:
                raise LogError("実測（measured）は、正式な測定計画でだけ集計できます。"
                               f"{manuscript} {position} の{labels[name]}が {found} です"
                               f"（正式な計画は {number}）。短縮した計画は架空のログ専用です")


def _check(row: dict[str, str], plan: dict[tuple[str, str], dict[str, int]]) -> None:
    for column, allowed in CHOICES.items():
        if row[column] not in allowed:
            raise LogError(f"{column} は {' / '.join(allowed)} のどれかにしてください")
    for column, pattern in PATTERNS.items():
        if not re.fullmatch(pattern, row[column]):
            raise LogError(f"{column} の書き方が正しくありません")
    if row["measurement"] not in ("initial", "retest-1"):
        raise LogError("再測定は 1 回までです。2 回目以降の再測定は受け付けません")
    if row["data_origin"] == "measured":
        _require_official(plan)
    planned = plan[row["manuscript"], row["position"]]
    if int(row["trial"]) > planned["trials"]:
        raise LogError(f"trial が測定計画の {planned['trials']} 回を超えています")
    if int(row["op"]) not in _ops(planned, row["stage"]):
        raise LogError("op の番号が、測定計画の段階と合いません")
    if row["status"] == "missing":
        if row["reason"] == "none" or row["response_ms"]:
            raise LogError("欠測では reason に理由を書き、response_ms を空にしてください")
    elif row["reason"] != "none":
        raise LogError("status が ok の行の reason は none にしてください")
    elif not re.fullmatch(r"[0-9]{1,7}(\.[0-9]{1,6})?", row["response_ms"]) \
            or not Decimal(row["response_ms"]):
        raise LogError("response_ms は 0 より大きい数値にしてください。欠測を 0 で埋めません")


def read_logs(texts: list[str], plan: dict[tuple[str, str], dict[str, int]]
              ) -> list[dict[str, str]]:
    rows, seen = [], set()
    for number, text in enumerate(texts, 1):
        for where, row in _read_csv(text, INPUT_COLUMNS, f"{number} 番目のログ"):
            try:
                _check(row, plan)
                key = tuple(row[c] for c in KEY)
                if key in seen:
                    raise LogError("同じ試行・同じ測定回・同じ op の記録が重複しています")
                seen.add(key)
            except LogError as error:
                raise LogError(f"{where}: {error}") from None
            rows.append(row)
    if not rows:
        raise LogError("計測ログに記録がありません")
    for column in SHARED:
        if len({r[column] for r in rows}) > 1:
            raise LogError(f"条件が混ざっています: {column}")
    for candidate in {r["candidate"] for r in rows}:
        for column in CONDITIONS:
            if len({r[column] for r in rows if r["candidate"] == candidate}) > 1:
                raise LogError(f"{candidate} の中で条件が混ざっています: {column}")
    return rows


def _stage_result(rows: dict[int, dict[str, str]], ops: range) -> tuple[Decimal | None, str]:
    """段階の代表値（対象打鍵の最大値）と理由。1 打でも欠ければ値を出さない。"""
    reasons = [rows[op]["reason"] if op in rows else "not_recorded" for op in ops]
    gaps = sorted({r for r in reasons if r != "none"})
    if gaps:
        return None, "+".join(gaps)
    return max(Decimal(rows[op]["response_ms"]) for op in ops), "ok"


def trial_values(rows: list[dict[str, str]], plan: dict[tuple[str, str], dict[str, int]]
                 ) -> list[dict]:
    """計画した全試行・全段階の代表値。採用した値の出所と、欠けた理由を残す。

    source は initial（初回）・retest（再測定）・pending（再測定待ち）・unmeasurable（測定不能）。
    """
    logs: dict[tuple, dict[int, dict[str, str]]] = defaultdict(dict)
    for row in rows:
        logs[tuple(row[c] for c in KEY[:-1])][int(row["op"])] = row
    output = []
    for candidate in sorted({r["candidate"] for r in rows}):
        conditions = next({c: r[c] for c in CONDITIONS} for r in rows
                          if r["candidate"] == candidate)
        for manuscript in MANUSCRIPTS:
            for position in POSITIONS:
                planned = plan[manuscript, position]
                for trial in map(str, range(1, planned["trials"] + 1)):
                    key = candidate, manuscript, position, trial
                    first, again = logs.get((*key, "initial"), {}), logs.get((*key, "retest-1"))
                    results = {s: _stage_result(first, _ops(planned, s)) for s in STAGES}
                    where = f"{candidate} {manuscript} {position} trial {trial}"
                    if again is not None and not first:
                        raise LogError(
                            f"再測定に対応する初回の記録がありません: {where}。初回のログも指定して"
                            "ください。初回が丸ごと残っていなければ、別のログに欠測の行を書きます")
                    if again is not None and all(v is not None for v, _ in results.values()):
                        raise LogError("欠測のない試行は再測定できません。"
                                       f"初回の値を使います: {where}")
                    for stage, (value, initial) in results.items():
                        source, retest = "initial", ""
                        if again is not None:
                            second, retest = _stage_result(again, _ops(planned, stage))
                        if value is None and again is None:
                            source = "pending"
                        elif value is None:
                            value = second
                            source = "retest" if value is not None else "unmeasurable"
                        output.append({
                            **conditions, "manuscript": manuscript, "position": position,
                            "trial": trial, "stage": stage, "value_ms": value, "source": source,
                            "initial": initial, "retest": retest})
    return output


def _median(values: list[Decimal]) -> Decimal:
    ordered, middle = sorted(values), len(values) // 2
    return ordered[middle] if len(ordered) % 2 else (ordered[middle - 1] + ordered[middle]) / 2


def _format(value: Decimal | None) -> str:
    return "" if value is None else f"{value:f}"


def summarize(values: list[dict]) -> list[dict[str, str]]:
    """原稿・段階別の集計。全部の値がそろわなければ、中央値と最大値を空にする。"""
    groups: dict[tuple, list[dict]] = defaultdict(list)
    for item in values:
        groups[item["candidate"], item["manuscript"], item["stage"]].append(item)
    output = []
    for (_, manuscript, stage), group in groups.items():
        valid = [v["value_ms"] for v in group if v["value_ms"] is not None]
        sources = {v["source"] for v in group}
        state = "unmeasurable" if "unmeasurable" in sources else \
            "pending" if "pending" in sources else "complete"
        complete = state == "complete"
        output.append({
            **{c: group[0][c] for c in CONDITIONS}, "manuscript": manuscript, "stage": stage,
            **{f"{p}_ms": " ".join(_format(v["value_ms"]) or "-" for v in group
                                   if v["position"] == p) for p in POSITIONS},
            "valid": str(len(valid)), "planned": str(len(group)),
            "median_ms": _format(_median(valid)) if complete else "",
            "max_ms": _format(max(valid)) if complete else "",
            "state": state,
            "gaps": " ".join(f"{v['position']}:{v['trial']}:{v['initial']}"
                             + (f">{v['retest']}" if v["retest"] else "")
                             for v in group if v["value_ms"] is None)})
    return output


def to_csv(rows: list[dict], columns: tuple[str, ...]) -> str:
    buffer = io.StringIO()
    writer = csv.DictWriter(buffer, columns, lineterminator="\n")
    writer.writeheader()
    writer.writerows({**r, "value_ms": _format(r["value_ms"])} if "value_ms" in r else r
                     for r in rows)
    return buffer.getvalue()


def _notes(values: list[dict]) -> list[str]:
    """人が確かめる必要のあること。"""
    notes = []
    for item in values:
        where = " ".join(item[c] for c in ("candidate", "manuscript", "position")) \
            + f" trial {item['trial']} {item['stage']}"
        if item["source"] == "pending":
            notes.append(f"欠測のため集計を保留: {where}（{item['initial']}）。"
                         "この試行だけを 1 回再測定できます")
        elif item["source"] == "unmeasurable":
            notes.append(f"再測定でも欠測のため測定不能: {where}"
                         f"（初回 {item['initial']}、再測定 {item['retest']}）")
        elif item["source"] == "retest":
            notes.append(f"再測定の値を採用: {where}（初回 {item['initial']}）")
    if {v["data_origin"] for v in values} == {"synthetic"}:
        notes.append("架空のログです。候補の性能を表しません")
    if len({v["candidate"] for v in values}) < 2:
        notes.append("もう一方の候補の記録がありません")
    elif len({v["end_event"] for v in values}) > 1:
        notes.append("end_event が候補で違います。測った区間の違いを報告に書いてください")
    return notes


def main(argv: list[str] | None = None) -> int:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure") and not stream.isatty():
            stream.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description="K04 の計測ログを集計する")
    parser.add_argument("logs", type=Path, nargs="+",
                        help="初回と再測定のログ。分かれていても全部指定する")
    parser.add_argument("--plan", type=Path, default=DEFAULT_PLAN,
                        help="測定計画（既定は benchmarks/k04/plan.csv）")
    parser.add_argument("--values", action="store_true",
                        help="集計の代わりに、試行ごとの代表値と採用した値の出所を出す")
    parser.add_argument("--out", type=Path, help="保存先。既にあるファイルには上書きしない")
    args = parser.parse_args(argv)
    try:
        plan = read_plan(args.plan.read_text(encoding="utf-8-sig"))
        values = trial_values(read_logs(
            [p.read_text(encoding="utf-8-sig") for p in args.logs], plan), plan)
        text = to_csv(values, VALUE_COLUMNS) if args.values else to_csv(
            summarize(values), SUMMARY_COLUMNS)
        if args.out is None:
            sys.stdout.write(text)
        else:
            with args.out.open("x", encoding="utf-8", newline="") as file:
                file.write(text)
            print("集計を保存しました")
        for note in _notes(values):
            print(f"注意: {note}", file=sys.stderr)
        return 0
    except LogError as error:
        print(f"中止: {error}", file=sys.stderr)
    except UnicodeDecodeError:
        print("中止: ログと測定計画の文字コードを UTF-8 にしてください", file=sys.stderr)
    except FileExistsError:
        print("中止: 保存先に同じ名前のファイルがあります。別の名前を指定してください。",
              file=sys.stderr)
    except OSError as error:
        print(f"中止: ファイルを読み書きできません（{error.strerror}）", file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main())
