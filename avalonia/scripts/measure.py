"""Avalonia 版の性能を、作者の Windows PC で測る。配布物の measure フォルダから動かす。

    py measure\\measure.py redisplay --drive ssd --photos "D:\\写真のコピー"

アプリを決めた順に起動し、計測ログを results フォルダに書く。写真の名前、場所、打った文は書かない。
手順と条件は docs/measurement-sheet.md、進め方は配布物の README.txt にある。
"""

from __future__ import annotations

import argparse
import csv
import ctypes
import json
import re
import stat
import subprocess
import sys
import tempfile
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent  # 配布物を展開したフォルダ
RUNS = 3
EXTRA_RUNS = 3


class MeasureError(Exception):
    """測定を続けられない。"""


class AppLost(MeasureError):
    """アプリが結果を残さずに終わった。"""


class Package:
    def __init__(self, root: Path) -> None:
        self.app = root / "app" / "Apeiron.Prototype.exe"
        self.workspace = root / "test-area" / "avalonia" / "workspace"
        self.database = root / "test-area" / "avalonia" / "search" / "memos-100k.sqlite3"
        self.results = root / "results"
        self.extra = self.results / "extra"  # 再起動後の追加測定。標準の記録と集計には混ぜない
        self.marker = self.results / "cache-cleared.txt"
        self.k_area = root / "work-k"  # K01〜K03 を手で試す試験領域
        # K04 の照合は領域の全ファイルを見るので、手で書き換えた原稿が混ざらないよう分ける
        self.k04_area = root / "work-k04"
        self.k04 = self.results / "k04"
        info = (root / "build-info.txt").read_text(encoding="utf-8")
        self.commit = re.search(r"コミット ([0-9a-f]{40})", info)[1]


# ---- Windows の設定 ----

def os_name() -> str:
    import winreg
    with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE,
                        r"SOFTWARE\Microsoft\Windows NT\CurrentVersion") as key:
        version = winreg.QueryValueEx(key, "DisplayVersion")[0]
    return f"Windows {11 if sys.getwindowsversion().build >= 22000 else 10} {version}"


def key_repeat() -> tuple[int, int]:
    """Windows に設定された、長押しの開始待ちと反復の間隔（ms）。"""
    delay, speed = ctypes.c_uint(), ctypes.c_uint()
    ctypes.windll.user32.SystemParametersInfoW(0x0016, 0, ctypes.byref(delay), 0)
    ctypes.windll.user32.SystemParametersInfoW(0x000A, 0, ctypes.byref(speed), 0)
    return (delay.value + 1) * 250, round(1000 / (2.5 + 27.5 * speed.value / 31))


def started_at() -> float:
    """PC を起動した時刻。「シャットダウン」は含まれないことがあるので、「再起動」を使ってもらう。"""
    ctypes.windll.kernel32.GetTickCount64.restype = ctypes.c_ulonglong
    return time.time() - ctypes.windll.kernel32.GetTickCount64() / 1000


# ---- 1 回の起動 ----

def launch(package: Package, args: argparse.Namespace, out: Path, conditions: dict[str, str],
           steps: list[dict], prefetch: int = 2, workspace: Path | None = None) -> dict:
    """アプリを 1 回起動し、終わるまで待つ。計測ログを out に書かせ、結果の概要を返す。"""
    expected = json.loads((HERE / "search-expected.json").read_text(encoding="utf-8"))["terms"]
    width, height = args.view.split("x")
    job = out.with_suffix(".job")
    content = {
        "Log": str(out), "Photos": args.photos and str(args.photos), "Database": str(package.database),
        "Prefetch": prefetch, "ViewWidth": int(width), "ViewHeight": int(height),
        "Conditions": conditions, "Steps": steps,
        "Expected": [{"Term": t["term"], "Count": t["count"], "IdsSha256": t["ids_sha256"]}
                     for t in expected],
        "LaunchedMs": time.time() * 1000,
    }
    job.write_text(json.dumps(content, ensure_ascii=False), encoding="utf-8")
    try:
        code = subprocess.run([package.app, "--workspace", workspace or package.workspace,
                               "--measure", job],
                              timeout=3600).returncode
    except subprocess.TimeoutExpired:
        raise AppLost("アプリが 1 時間たっても終わりません") from None
    finally:
        job.unlink()  # 写真の場所が入っているので残さない
    summary = out.with_suffix(".json")
    if not summary.is_file():
        raise AppLost(f"アプリが結果を書かずに終わりました（コード {code}）")
    result = json.loads(summary.read_text(encoding="utf-8"))
    summary.unlink()
    if notice := result.pop("ime_notice", ""):
        print(f"  注意: {notice}")
    if result["error"] or code:
        raise MeasureError(result["error"] or f"アプリがコード {code} で終わりました")
    if problem := result.pop("typing_problem", ""):
        print(f"  変換中に記録できなかった打鍵: {problem}")
    if result.get("search_correct") is False:
        print("  注意: 10 万件の検索で、件数か中身が期待値と違います")
    if result.get("view", args.view) != args.view:
        print(f"  注意: 写真の表示領域が {args.view} にならず、{result['view']} で測りました")
    return result


def step(do: str, **values: object) -> dict:
    return {"Do": do, **values}


PASS, SEARCH, OPEN = step("pass"), step("search"), step("open")
AUTO = step("B03")


def conditions_of(package: Package, args: argparse.Namespace, drive: str, phase: str, run: int) -> dict[str, str]:
    return {
        "data_origin": args.data_origin, "commit": package.commit, "build": "release", "os": os_name(),
        "drive": drive, "phase": phase, "os_cache": "after_reboot" if phase == "initial" else "warm",
        "run": str(run),
    }


def typing_steps() -> list[dict]:
    return [step("B04", InputKind=kind, Loading=loading)
            for kind in ("composing", "committed") for loading in (False, True)]


# ---- 測定のまとまり ----

def log_of(package: Package, drive: str, phase: str, run: int) -> Path:
    return package.results / f"avalonia-{drive}-{phase}-run{run}.csv"


def extra_log_of(package: Package, drive: str, run: int) -> Path:
    return package.extra / f"avalonia-{drive}-initial-extra{run}.csv"


def has_record(target: Path) -> bool:
    """記録が、概要だけでも残っているか。あれば上書きしない。"""
    return target.exists() or target.with_suffix(".json").exists()


def measure_run(package: Package, args: argparse.Namespace, phase: str, run: int) -> None:
    """1 回分（同じ run 番号の全部の条件）を測る。"""
    initial = phase == "initial"
    delay, repeat = args.hold
    launches: list[tuple[str, list[dict], int]] = [
        ("起動・一覧・切り替え", [step("B01"), step("B02"), AUTO, PASS, SEARCH], 2)]
    if not initial:
        launches.insert(0, ("準備（一巡と 4 語の検索。記録しない）", [OPEN, PASS, SEARCH], 2))
        if args.drive == "ssd":
            typing = [] if args.skip_typing else typing_steps()
            launches += [
                ("文字入力・検索", [OPEN, *typing, step("B05"), PASS], 2),
                ("切り替え（先読みなし）", [OPEN, AUTO, PASS], 0),
                ("切り替え（長押し）", [OPEN, step("B03", InputMode="hold", RepeatMs=repeat,
                                                   InitialDelayMs=delay)], 2)]
    record(package, args, log_of(package, args.drive, phase, run),
           conditions_of(package, args, args.drive, phase, run), f"{run} 回目", launches)


def record(package: Package, args: argparse.Namespace, target: Path, conditions: dict[str, str],
           label: str, launches: list[tuple[str, list[dict], int]]) -> None:
    """アプリを順に起動し、全部が終わったら target に残す。途中で止まった回は、別の場所に残して使わない。"""
    if has_record(target):
        raise MeasureError(f"記録がすでにあるので測りません（{target.name}）")
    folder, name = target.parent, target.stem
    work = folder / f"{name}-working"
    if work.exists():  # 前に、測定の途中で閉じられた
        work.rename(folder / f"{name}-stopped-{time.strftime('%Y%m%d-%H%M%S')}-old")
    work.mkdir(parents=True)
    logs, results = [], []
    try:
        for number, (title, steps, prefetch) in enumerate(launches, 1):
            print(f"{label} {number}/{len(launches)}　{title}", flush=True)
            log = work / f"{number}.csv"
            results.append(launch(package, args, log, conditions, steps, prefetch))
            logs.append(log.read_text(encoding="utf-8-sig").splitlines())
            time.sleep(2)
    except (MeasureError, KeyboardInterrupt):
        stopped = folder / f"{name}-stopped-{time.strftime('%Y%m%d-%H%M%S')}"
        work.rename(stopped)
        print(f"ここまでの記録は {stopped.name} に残しました（集計には使いません）")
        raise
    lines = [logs[0][0], *(line for log in logs for line in log[1:])]
    temp = work / "all.csv"
    temp.write_text("\n".join(lines) + "\n", encoding="utf-8")
    temp.rename(target)
    target.with_suffix(".json").write_text(
        json.dumps({k: v for r in results for k, v in r.items()}, ensure_ascii=False), encoding="utf-8")
    for file in work.iterdir():
        file.unlink()
    work.rmdir()


def cmd_check(package: Package, args: argparse.Namespace) -> None:
    """測る前の試し。取り出した JPEG の一覧を作り、日本語入力を自動で打てるかを確かめる。記録は残さない。"""
    package.results.mkdir(exist_ok=True)
    target = package.results / "avalonia-extract.csv"
    log = package.results / "check.csv"
    conditions = conditions_of(package, args, "ssd", "redisplay", 1)
    result = launch(package, args, log, conditions, [OPEN, step("extract")])
    log.unlink()
    log.with_suffix(".extract.csv").replace(target)
    missing = target.read_text(encoding="utf-8-sig").count(",missing,")
    delay, repeat = args.hold
    print(f"写真 {result['photos']} 枚。取り出せない写真 {missing} 枚")
    print(f"長押しは、開始待ち {delay} ms・間隔 {repeat} ms で測ります（Windows の設定）")
    if args.skip_typing:
        return
    print("続けて、日本語入力を 2〜3 分試します", flush=True)
    problems = []
    for kind, name in (("composing", "変換中"), ("committed", "確定時")):
        # 片方が止まっても、もう片方の結果を知らせる
        try:
            launch(package, args, log, conditions, [OPEN, step("B04", InputKind=kind)])
            with log.open(encoding="utf-8-sig", newline="") as file:
                rows = list(csv.DictReader(file))
            log.unlink()
            good = sum(row["status"] == "ok" for row in rows)
            print(f"{name}: {len(rows)} 回のうち {good} 回を記録できました", flush=True)
            if good != len(rows):
                problems.append(f"{name}に、記録できない回がありました（上の表示も知らせてください）")
        except MeasureError as error:
            print(f"{name}: 止まりました", flush=True)
            problems.append(str(error))
        time.sleep(2)
    if problems:
        raise MeasureError("／".join(problems))
    print("準備はできています")


def cmd_redisplay(package: Package, args: argparse.Namespace) -> None:
    package.results.mkdir(exist_ok=True)
    measured = 0
    for run in range(1, args.runs + 1):
        target = log_of(package, args.drive, "redisplay", run)
        if has_record(target):
            print(f"{run} 回目は記録があるので飛ばします（{target.name}）")
            continue
        measure_run(package, args, "redisplay", run)
        measured += 1
    print("終わりました。PC を使って構いません" if measured else "どの回も記録があるため、測っていません")


def cmd_reset(package: Package, _: argparse.Namespace) -> None:
    """初回の測定の準備。アプリが作った画像の控えだけを消す。"""
    cache = package.workspace / ".apeiron" / "cache"
    for folder in (cache.parent, cache):
        info = folder.lstat() if folder.exists() else None
        if info and (stat.S_ISLNK(info.st_mode) or getattr(info, "st_reparse_tag", 0)):
            raise MeasureError("控えの場所がリンクのため、消しません")
    files = list(cache.iterdir()) if cache.exists() else []
    if other := [f for f in files if not re.fullmatch(r"[0-9a-f]{64}\.jpg(\.tmp)?", f.name)]:
        raise MeasureError(f"アプリが作ったものではないファイルが {len(other)} 件あるため、消しません")
    for file in files:
        file.unlink()
    package.results.mkdir(exist_ok=True)
    package.marker.write_text(str(time.time()), encoding="utf-8")
    print(f"画像の控えを {len(files)} 件消しました。PC を「再起動」してから、initial か extra を実行してください")


def use_marker(package: Package) -> None:
    """reset と再起動が済んでいることを確かめ、準備済みの目印を消す。1 度測ると初回ではなくなる。"""
    cache = package.workspace / ".apeiron" / "cache"
    if not package.marker.is_file() or cache.exists() and any(cache.iterdir()):
        raise MeasureError("先に reset を実行し、PC を再起動してください")
    if started_at() < float(package.marker.read_text(encoding="utf-8")):
        raise MeasureError("reset の後に PC を再起動していません（「シャットダウン」ではなく「再起動」）")
    package.marker.unlink()


def cmd_initial(package: Package, args: argparse.Namespace) -> None:
    target = log_of(package, args.drive, "initial", 1)
    if has_record(target):  # 目印を消す前に確かめ、再起動をむだにしない
        raise MeasureError(f"初回の記録がすでにあるので、測っていません（{target.name}）。追加で測るときは extra を使います")
    use_marker(package)
    measure_run(package, args, "initial", 1)
    print("終わりました。PC を使って構いません")


def extra_done(package: Package, drive: str) -> int:
    return sum(extra_log_of(package, drive, n).exists() for n in range(1, EXTRA_RUNS + 1))


def cmd_extra(package: Package, args: argparse.Namespace) -> None:
    """再起動後の起動（B01）を、初回の記録とは別に 1 回ずつ測る。HDD では続けて B02 も測る。"""
    free = [n for n in range(1, EXTRA_RUNS + 1) if not has_record(extra_log_of(package, args.drive, n))]
    if not free:
        raise MeasureError(f"{args.drive.upper()} の追加測定は {EXTRA_RUNS} 回分の記録があるので、測っていません")
    use_marker(package)
    number = free[0]
    steps = [step("B01"), step("B02")] if args.drive == "hdd" else [step("B01")]
    # run 1 は標準の初回。続きの番号にし、標準の集計に誤って渡しても計画にない回として止まるようにする
    record(package, args, extra_log_of(package, args.drive, number),
           conditions_of(package, args, args.drive, "initial", number + 1), f"追加 {number} 回目",
           [("起動と一覧" if args.drive == "hdd" else "起動", steps, 2)])
    print(f"追加 {number} 回目を記録しました（SSD {extra_done(package, 'ssd')}/{EXTRA_RUNS}、"
          f"HDD {extra_done(package, 'hdd')}/{EXTRA_RUNS}）。PC を使って構いません")


def cmd_extra_summary(package: Package, _: argparse.Namespace) -> None:
    """追加測定の時間を 1 つの表にする。標準の集計には入れない。"""
    rows = []
    for drive in ("ssd", "hdd"):
        print(f"{drive.upper()}: {extra_done(package, drive)}/{EXTRA_RUNS} 回を測り終えています")
        for number in range(1, EXTRA_RUNS + 1):
            log = extra_log_of(package, drive, number)
            if not log.exists():
                continue
            with log.open(encoding="utf-8-sig", newline="") as file:
                for row in csv.DictReader(file):
                    done = row["status"] == "ok"
                    rows.append([row["commit"], row["os"], drive, number, row["scenario"], row["metric"],
                                 f"{float(row['ended_ms']) - float(row['started_ms']):.1f}" if done else "",
                                 row["status"]])
    if not rows:
        raise MeasureError("追加測定の記録がありません")
    out = package.extra / f"summary-extra-{time.strftime('%Y%m%d-%H%M%S')}.csv"
    with out.open("x", encoding="utf-8-sig", newline="") as file:
        csv.writer(file).writerows(
            [["commit", "os", "drive", "extra", "scenario", "metric", "ms", "status"], *rows])
    print(f"→ extra\\{out.name}")


def cmd_summary(package: Package, args: argparse.Namespace) -> None:
    logs = sorted(package.results.glob("avalonia-*-run?.csv"))
    if not logs:
        raise MeasureError("計測ログがありません")
    infos = [json.loads(log.with_suffix(".json").read_text(encoding="utf-8")) for log in logs]
    if len({info["photos"] for info in infos}) != 1:
        raise MeasureError("写真の枚数が違う記録が混ざっています")
    if searched := [info for info in infos if "sqlite" in info]:
        print(f"検索：SQLite {searched[0]['sqlite']}、本文の比較（追加の索引なし、作成時間 0）、"
              f"{searched[0]['database_bytes']:,} バイト、正しさ "
              f"{'一致' if all(i['search_correct'] for i in searched) else '不一致あり'}")
    stamp = time.strftime("%Y%m%d-%H%M%S")
    for name, extra in (("summary", []), ("summary-pooled", ["--pool-runs"])):
        out = package.results / f"{name}-{stamp}.csv"
        command = [sys.executable, HERE / "summarize.py", *logs, "--photos", str(infos[0]["photos"]),
                   "--out", out, *extra]
        if subprocess.run(command).returncode:
            raise MeasureError("集計できませんでした")
        print(f"→ {out.name}", flush=True)


# ---- K01〜K04 ----

def testdata(package: Package, *command: str) -> subprocess.CompletedProcess:
    """共通の testdata.py を、この配布物の K04 の試験領域に対して動かす。"""
    return subprocess.run([sys.executable, HERE / "testdata" / "testdata.py", *command,
                           "--candidate", "avalonia", "--out", package.k04_area],
                          capture_output=True, text=True, encoding="utf-8")


def cmd_k_open(package: Package, _: argparse.Namespace) -> None:
    """K01〜K03 の原稿を、アプリで開く。"""
    subprocess.Popen([package.app, "--workspace", package.k_area / "avalonia" / "workspace"])
    print("アプリで K の原稿を開きました")


def k04_plan() -> list[dict]:
    """18 試行。原稿と位置は、共通の k04-input.json のとおり。"""
    content = json.loads((HERE / "testdata" / "samples" / "k04-input.json").read_text(encoding="utf-8"))
    return [{"File": m["file"], "Kind": m["manuscript"], "Position": p["position"], "Offset": p["offset"],
             "Before": p["before"], "After": p["after"], "Trial": trial}
            for m in content["manuscripts"] for p in m["positions"] for trial in range(1, RUNS + 1)]


def k04_log(package: Package, item: dict, measurement: str) -> Path:
    return package.k04 / f"{measurement}-{item['Kind']}-{item['Position']}-{item['Trial']}.csv"


def k04_reset(package: Package, kind: str) -> None:
    """原稿を最初の内容に戻す。期待値と違う内容は、消さずに残してから戻す。"""
    if testdata(package, "k-reset", "--manuscript", kind).returncode == 0:
        return
    keep = package.k04 / f"kept-{kind}-{time.strftime('%Y%m%d-%H%M%S')}.md"
    done = testdata(package, "k-reset", "--manuscript", kind, "--keep", str(keep))
    if done.returncode:
        raise MeasureError(f"K04 の原稿を最初の内容に戻せません。{done.stderr.strip()}")
    print(f"  期待値と違った原稿を {keep.name} に残しました")


def k04_trial(package: Package, args: argparse.Namespace, item: dict, measurement: str, out: Path) -> dict:
    """1 試行。アプリを起動し、保存した原稿を共通の k-verify で照合する。"""
    for kind in ("short", "long"):  # 前の試行の原稿も戻す。残ると照合が不一致になる
        k04_reset(package, kind)
    conditions = {"data_origin": args.data_origin, "commit": package.commit, "build": "release",
                  "os": os_name(), "ime": args.ime}
    part = out.with_name(out.stem + "-working.csv")
    result = launch(package, args, part, conditions,
                    [step("K04", Manuscript=item | {"Measurement": measurement})],
                    workspace=package.k04_area / "avalonia" / "workspace")
    result["verified"] = bool(result.get("saved")) and testdata(
        package, "k-verify", "--state", f"k04-{item['Kind']}-{item['Position']}").returncode == 0
    out.with_suffix(".json").write_text(json.dumps(result, ensure_ascii=False), encoding="utf-8")
    part.rename(out)
    if not result.get("stopped"):
        for problem in k04_problems(result):
            print(f"  注意: {problem}")
    return result


def k04_problems(result: dict) -> list[str]:
    """保存と再読込の問題。アプリが結果を返さなかった項目も、問題なしとはみなさない。"""
    checks = (("saved", "原稿を保存できていません"), ("verified", "保存した原稿が期待値と違います"),
              ("opened", "保存した原稿を開き直せません"), ("reopened", "開き直した本文が期待値と違います"))
    return [text if result.get(key) is False else f"{text}（結果の記録なし）"
            for key, text in checks if result.get(key) is not True]


def k04_gaps(log: Path) -> dict[str, int]:
    """欠測の理由と件数。欠測がなければ空。"""
    gaps: dict[str, int] = {}
    with log.open(encoding="utf-8-sig", newline="") as file:
        for row in csv.DictReader(file):
            if row["status"] != "ok":
                gaps[row["reason"]] = gaps.get(row["reason"], 0) + 1
    return gaps


def cmd_k04_check(package: Package, args: argparse.Namespace) -> None:
    """測る前の試し。短文の中央で 1 試行だけ動かす。記録は残さない。"""
    package.k04.mkdir(parents=True, exist_ok=True)
    item = next(i for i in k04_plan() if (i["Kind"], i["Position"]) == ("short", "middle"))
    # 前からあるファイルに触れないよう、新しく作ったフォルダの中だけを使い、そこだけを片付ける
    with tempfile.TemporaryDirectory(prefix="check-", dir=package.k04, ignore_cleanup_errors=True) as folder:
        out = Path(folder) / "trial.csv"
        result = k04_trial(package, args, item, "initial", out)
        gaps = k04_gaps(out)
    k04_reset(package, item["Kind"])
    print(f"左右キー: {result.get('clause', '未確認')}、Esc: {result.get('escape_presses', '未確認')} 回、"
          f"手での変換: {'あり' if result.get('converted_by_hand') else 'なし'}")
    if result.get("stopped"):
        raise MeasureError(result["stopped"])
    if problems := ([f"欠測 {gaps}"] if gaps else []) + k04_problems(result):
        raise MeasureError("、".join(problems))
    print("準備はできています")


def cmd_k04(package: Package, args: argparse.Namespace) -> None:
    """18 試行を測り、欠測した試行だけを 1 回測り直す。"""
    package.k04.mkdir(parents=True, exist_ok=True)
    plan = k04_plan()
    troubled: list[str] = []

    def run(item: dict, measurement: str, label: str) -> None:
        out = k04_log(package, item, measurement)
        name = f"{item['Kind']} {item['Position']} {item['Trial']} 回目"
        print(f"{label}　{name}", flush=True)
        try:
            result = k04_trial(package, args, item, measurement, out)
        except AppLost:
            # 始めた試行なので、記録が残らなかったことを残す。集計では欠測になる
            out.with_suffix(".lost").touch()
            raise
        if result.get("stopped"):
            # 同じ理由で残りの試行まで欠測にしないよう、ここで止めて知らせてもらう
            raise MeasureError(f"{name}: {result['stopped']}。この試行は欠測として残しました")
        if k04_problems(result):
            troubled.append(name)
        time.sleep(1)

    def started(item: dict, measurement: str) -> bool:
        log = k04_log(package, item, measurement)
        return log.exists() or log.with_suffix(".lost").exists()

    for number, item in enumerate(plan, 1):
        if not started(item, "initial"):
            run(item, "initial", f"{number}/{len(plan)}")
    for item in plan:
        first = k04_log(package, item, "initial")
        if (not first.exists() or k04_gaps(first)) and not started(item, "retest-1"):
            run(item, "retest-1", "測り直し")
    print("終わりました。PC を使って構いません")
    if troubled:
        print(f"注意: 保存か再読込に問題のあった試行があります（{'、'.join(troubled)}）。この表示も知らせてください")


def cmd_k04_summary(package: Package, _: argparse.Namespace) -> None:
    plan = k04_plan()
    items = [(item, m) for item in plan for m in ("initial", "retest-1")]
    logs = [log for item, m in items if (log := k04_log(package, item, m)).exists()]
    if not logs:
        raise MeasureError("K04 の記録がありません")
    stamp = time.strftime("%Y%m%d-%H%M%S")
    with logs[0].open(encoding="utf-8-sig", newline="") as file:
        sample = next(csv.DictReader(file))
    lost = [sample | {"manuscript": item["Kind"], "position": item["Position"], "trial": str(item["Trial"]),
                      "measurement": m, "stage": "composing", "op": "1", "status": "missing",
                      "reason": "not_recorded", "response_ms": ""}
            for item, m in items if k04_log(package, item, m).with_suffix(".lost").exists()]
    if lost:
        extra = package.k04 / f"lost-{stamp}.csv"
        with extra.open("x", encoding="utf-8", newline="") as file:
            writer = csv.DictWriter(file, list(sample), lineterminator="\n")
            writer.writeheader()
            writer.writerows(lost)
        logs.append(extra)
    for name, option in (("k04-summary", []), ("k04-values", ["--values"])):
        out = package.results / f"{name}-{stamp}.csv"
        if subprocess.run([sys.executable, HERE / "k04_summarize.py", *logs, "--out", out, *option]).returncode:
            raise MeasureError("集計できませんでした")
        print(f"→ {out.name}", flush=True)
    out = package.results / f"k04-checks-{stamp}.csv"
    columns = ["saved", "verified", "opened", "reopened", "scrolled_px", "clause", "escape_presses", "converted_by_hand"]
    with out.open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file, lineterminator="\n")
        writer.writerow(["manuscript", "position", "trial", "measurement", *columns, "stopped"])
        for item, m in items:
            info = k04_log(package, item, m).with_suffix(".json")
            if info.exists():
                result = json.loads(info.read_text(encoding="utf-8"))
                writer.writerow([item["Kind"], item["Position"], item["Trial"], m,
                                 *(result.get(c, "") for c in columns), bool(result.get("stopped"))])
    print(f"→ {out.name}")


def ime_name(text: str) -> str:
    if not re.fullmatch(r"[A-Za-z][A-Za-z0-9 .]{0,40}", text):
        raise argparse.ArgumentTypeError('"ATOK 36.0.5" のように、英数字で書いてください')
    return text


def view_size(text: str) -> str:
    if not re.fullmatch(r"[1-9][0-9]{2,4}x[1-9][0-9]{2,4}", text):
        raise argparse.ArgumentTypeError("1280x856 のように書いてください")
    return text


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Avalonia 版の性能を測る")
    commands = parser.add_subparsers(dest="command", required=True)
    for name, function, text in (
            ("check", cmd_check, "写真のフォルダを開けるか試し、取り出した JPEG の一覧を作る"),
            ("redisplay", cmd_redisplay, "再表示を 3 回測る"),
            ("reset", cmd_reset, "初回の準備。画像の控えを消す"),
            ("initial", cmd_initial, "再起動した後に、初回を 1 回測る"),
            ("extra", cmd_extra, "再起動した後に、起動（HDD は一覧も）を追加で 1 回測る"),
            ("extra-summary", cmd_extra_summary, "追加測定の時間を表にする"),
            ("summary", cmd_summary, "これまでの記録を集計する"),
            ("k-open", cmd_k_open, "K01〜K03 の原稿をアプリで開く"),
            ("k04-check", cmd_k04_check, "K04 を 1 試行だけ試す。記録は残さない"),
            ("k04", cmd_k04, "K04 の 18 試行を測る"),
            ("k04-summary", cmd_k04_summary, "K04 の記録を集計する")):
        command = commands.add_parser(name, help=text, description=text)
        command.set_defaults(function=function)
        if name in ("check", "redisplay", "initial", "extra"):
            command.add_argument("--photos", type=Path, required=True, help="RAW をコピーしたフォルダ")
            command.add_argument("--view", type=view_size, default="1280x856",
                                 help="写真を表示する領域の大きさ（ピクセル）")
            command.add_argument("--hold", type=int, nargs=2, metavar=("開始待ち", "間隔"),
                                 help="長押しの値（ms）。省くと Windows の設定")
            # 次の 3 つは自動試験だけで使う
            command.add_argument("--data-origin", default="measured", help=argparse.SUPPRESS)
            command.add_argument("--runs", type=int, default=RUNS, help=argparse.SUPPRESS)
            command.add_argument("--skip-typing", action="store_true", help=argparse.SUPPRESS)
        if name in ("k04-check", "k04"):
            command.set_defaults(photos=None, view="1280x806")  # 写真は開かない
            command.add_argument("--ime", type=ime_name, required=True, help='日本語入力の名前と版。例 "ATOK 36.0.5"')
            command.add_argument("--data-origin", default="measured", help=argparse.SUPPRESS)
        if name in ("redisplay", "initial", "extra"):
            command.add_argument("--drive", choices=("ssd", "hdd"), required=True)
    args = parser.parse_args(argv)
    try:
        package = Package(ROOT)
        if "photos" in args:
            if args.photos is not None:
                if not args.photos.is_dir():
                    raise MeasureError("写真のフォルダが見つかりません")
                args.photos = args.photos.resolve()
                args.hold = tuple(args.hold or key_repeat())
            print("5 秒後に始めます。終わるまで、キーボードとマウスに触らないでください", flush=True)
            time.sleep(5)
        args.function(package, args)
        return 0
    except MeasureError as error:
        print(f"止まりました: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    for stream in (sys.stdout, sys.stderr):
        stream.reconfigure(encoding="utf-8")
    sys.exit(main())
