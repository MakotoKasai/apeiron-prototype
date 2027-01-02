"""K04 の架空の計測ログと、その集計例を作る。値はすべて作り物で、実測ではない。"""

from __future__ import annotations

import sys
from pathlib import Path

import k04_summarize as k04

SAMPLE = Path(__file__).parent / "k04/sample"
# 見やすいように、変換中の対象打鍵を 3 打に減らした計画。実測用は k04/plan.csv
PLAN = "manuscript,position,trials,composing_ops,committed_ops\n" + "".join(
    f"{m},{p},3,3,1\n" for m in k04.MANUSCRIPTS for p in k04.POSITIONS)
BASE = {
    "data_origin": "synthetic", "candidate": "avalonia", "commit": "0000000",
    "build": "release", "os": "Windows 11 25H2", "ime": "Sample IME 1.0",
    "display_scale": "100", "interval_ms": "500", "start_event": "sample_start",
    "end_event": "sample_end",
}
PLACES = [(p, str(t)) for p in k04.POSITIONS for t in range(1, 4)]


def trial(candidate: str, manuscript: str, place: tuple[str, str], measurement: str,
          values: list) -> list[dict[str, str]]:
    """1 試行分の行。値が文字列なら欠測の理由、None なら記録そのものがない。"""
    rows = []
    for op, value in enumerate(values, 1):
        if value is None:
            continue
        missing = isinstance(value, str)
        rows.append({
            **BASE, "candidate": candidate, "manuscript": manuscript, "position": place[0],
            "trial": place[1], "measurement": measurement,
            "stage": "committed" if op == len(values) else "composing", "op": str(op),
            "status": "missing" if missing else "ok", "reason": value if missing else "none",
            "response_ms": "" if missing else str(value)})
    return rows


def build_logs() -> dict[str, str]:
    """初回と再測定を別のファイルに分けたログ。初回のログは再測定の後も変えない。"""
    first, again = [], []
    for number, place in enumerate(PLACES, 1):
        # 短文は全部そろう例。確定時の 1〜9 ms は中央値 5、最大 9 になる
        composing = [12, 48, 19] if number == 1 else [10 + number, 20 + number, 15]
        first += trial("avalonia", "short", place, "initial", [*composing, number])
        values = [20, 30 + number, 25, 10 + number]
        if place == ("middle", "2"):  # 変換中だけ欠け、再測定で復旧する例。確定時は初回の 15 のまま
            first += trial("avalonia", "long", place, "initial", [20, "not_drawn", 25, 15])
            again += trial("avalonia", "long", place, "retest-1", [22, 41, 27, 11])
        elif place == ("end", "3"):  # 確定時が再測定でも欠け、測定不能になる例
            first += trial("avalonia", "long", place, "initial", [20, 39, 25, "interrupted"])
            again += trial("avalonia", "long", place, "retest-1", [21, 33, 26, "not_drawn"])
        else:
            first += trial("avalonia", "long", place, "initial", values)
        first += trial("tauri", "short", place, "initial", [14, 24 + number, 18, 6 + number])
        if place != ("head", "3"):  # 記録のない試行があり、再測定を待つ例
            first += trial("tauri", "long", place, "initial", values)
    return {"trials-initial-synthetic.csv": k04.to_csv(first, k04.INPUT_COLUMNS),
            "trials-retest-synthetic.csv": k04.to_csv(again, k04.INPUT_COLUMNS)}


def build_all() -> dict[str, str]:
    logs, plan = build_logs(), k04.read_plan(PLAN)
    values = k04.trial_values(k04.read_logs(list(logs.values()), plan), plan)
    return {"plan-synthetic.csv": PLAN, **logs,
            "values-synthetic.csv": k04.to_csv(values, k04.VALUE_COLUMNS),
            "summary-synthetic.csv": k04.to_csv(k04.summarize(values), k04.SUMMARY_COLUMNS)}


if __name__ == "__main__":
    if not sys.stdout.isatty():  # Windows で出力をつなぎ替えても、日本語を書けるようにする
        sys.stdout.reconfigure(encoding="utf-8")
    SAMPLE.mkdir(parents=True, exist_ok=True)
    for name, text in build_all().items():
        (SAMPLE / name).write_text(text, encoding="utf-8", newline="\n")
    sys.stdout.write("benchmarks/k04/sample を作り直しました\n")
