"""架空の計測ログと、その集計例を作る。値はすべて作り物で、実測ではない。"""

from __future__ import annotations

import csv
import io
import sys
from pathlib import Path

import summarize

SAMPLE = Path(__file__).parent / "sample"
BASE = {
    "data_origin": "synthetic", "candidate": "avalonia", "commit": "0000000",
    "build": "release", "os": "Windows 11 25H2", "display_scale": "100",
    "view_px": "1280x856", "drive": "ssd", "phase": "redisplay", "os_cache": "warm",
    "run": "1", "scenario": "B03", "metric": "photo_drawn", "method": "internal",
    "end_event": "sample_event", "prefetch": "2", "cache_limit": "5",
    "input_mode": "auto", "repeat_ms": "500", "initial_delay_ms": "none",
    "input_kind": "none", "image_loading": "no",
}
TYPING = {"scenario": "B04", "metric": "text_drawn", "input_mode": "single",
          "repeat_ms": "none"}
VIDEO = {"method": "video", "input_mode": "single", "repeat_ms": "none"}
MECHANIC = {"candidate": "photo-mechanic", "commit": "none", "prefetch": "unknown",
            "cache_limit": "unknown"}

# （条件, 予定回数, 各回の所要時間か結果）
CASES: list[tuple[dict[str, str], int, list]] = [
    # 20 件中 1 件だけ 101 ms なら 95 パーセンタイルは 100 ms、2 件なら 101 ms
    ({**TYPING, "input_kind": "composing"}, 20, [100] * 19 + [101]),
    ({**TYPING, "input_kind": "committed"}, 20, [100] * 18 + [101] * 2),
    ({**TYPING, "input_kind": "composing", "image_loading": "yes"}, 20, [60] * 18),
    # 偶数件の中央値、未描画、失敗
    ({}, 4, [40, 60, 80, 300]),
    ({"run": "2"}, 4, [50, 70, "undrawn", "failed"]),
    ({"run": "3"}, 4, [50, 70, 90, 301]),
    ({"prefetch": "0"}, 2, ["undrawn", "failed"]),
    ({"input_mode": "hold", "repeat_ms": "33", "initial_delay_ms": "250"}, 3, [90, "undrawn", 110]),
    ({"drive": "hdd", "phase": "initial", "os_cache": "after_reboot"}, 2, [180, 220]),
    ({"candidate": "tauri"}, 4, [45, 65, 85, 120]),
    # 計画は 3 回。run 2 が丸ごとない例（まとめると 20 回分の不足になる）
    ({**TYPING, "input_kind": "committed", "image_loading": "yes"}, 20, [100] * 20),
    ({**TYPING, "input_kind": "committed", "image_loading": "yes", "run": "3"}, 20, [100] * 20),
    # 録画はフレーム数で記録する（240 fps）
    (VIDEO, 2, [12, 24]),
    ({**VIDEO, **MECHANIC}, 2, [12, 18]),
]


# 上の架空のログに合わせた測定計画。実測用の計画は plan.csv。
PLAN = """\
candidate,scenario,method,drive,phase,os_cache,prefetch,cache_limit,input_mode,repeat_ms,input_kind,image_loading,runs,trials
app,B03,internal,ssd,redisplay,warm,2,5,auto,500,none,no,3,4
app,B03,internal,ssd,redisplay,warm,0,5,auto,500,none,no,1,2
app,B03,internal,ssd,redisplay,warm,2,5,hold,33,none,no,1,3
app,B03,internal,hdd,initial,after_reboot,2,5,auto,500,none,no,1,2
*,B03,video,ssd,redisplay,warm,*,*,single,none,none,no,1,2
app,B04,internal,ssd,redisplay,warm,2,5,single,none,composing,*,1,20
app,B04,internal,ssd,redisplay,warm,2,5,single,none,committed,no,1,20
app,B04,internal,ssd,redisplay,warm,2,5,single,none,committed,yes,3,20
"""


def build_log() -> str:
    buffer = io.StringIO()
    writer = csv.DictWriter(buffer, summarize.INPUT_COLUMNS, restval="", lineterminator="\n")
    writer.writeheader()
    for conditions, planned, values in CASES:
        for trial, value in enumerate(values, 1):
            row = {**BASE, **conditions, "planned_trials": planned, "trial": trial,
                   "status": value if isinstance(value, str) else "ok"}
            if row["method"] == "video":
                row |= {"frames": value, "fps": 240}
            else:
                row["started_ms"] = 1000 + trial * 500
                if row["status"] == "ok":
                    row["ended_ms"] = row["started_ms"] + value
            writer.writerow(row)
    return buffer.getvalue()


def build_all() -> dict[str, str]:
    log = build_log()
    rows = summarize.read_log(log)
    plan = summarize.read_plan(PLAN)
    return {
        "trials-synthetic.csv": log,
        "plan-synthetic.csv": PLAN,
        "summary-synthetic.csv": summarize.to_csv(summarize.summarize(rows, plan)),
        "summary-pooled-synthetic.csv": summarize.to_csv(summarize.summarize(
            rows, plan, pool_runs=True)),
    }


if __name__ == "__main__":
    SAMPLE.mkdir(exist_ok=True)
    for name, text in build_all().items():
        (SAMPLE / name).write_text(text, encoding="utf-8", newline="\n")
    sys.stdout.write("benchmarks/sample を作り直しました\n")
