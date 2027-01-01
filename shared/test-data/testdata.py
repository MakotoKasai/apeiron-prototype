"""架空データの生成・照合・片付けの入口。使い方は README.md を参照。"""

from __future__ import annotations

import argparse
import sqlite3
import sys
from pathlib import Path

if sys.version_info < (3, 12):
    sys.exit("Python 3.12 以降が必要です。README の「準備」を確認してください。")

import area
import search_db

DEFAULT_OUT = Path(__file__).resolve().parents[2] / "work"


def _candidates(value: str) -> tuple[str, ...]:
    return area.CANDIDATES if value == "both" else (value,)


def cmd_prepare(args: argparse.Namespace) -> int:
    report = area.prepare(args.out, _candidates(args.candidate), args.photos)
    for candidate, result in report.items():
        if result["created"]:
            print(f"{candidate}: 新しく作成 {len(result['created'])} 件、"
                  f"作成済み {len(result['same'])} 件")
        else:
            print(f"{candidate}: 用意済みのため、何も書き込んでいません")
        for key, label in (("changed", "生成時から変更あり（残しました）"),
                           ("missing", "見つからない（作り直していません）")):
            for name in result[key]:
                print(f"  {label}: {name}")
        if result["changed"] or result["missing"]:
            print("  最初の状態に戻すには、clean で片付けてから prepare を実行してください。")
    return 0


def cmd_search_db(args: argparse.Namespace) -> int:
    marker = area.require_area(args.out)
    for candidate in _candidates(args.candidate):
        if candidate not in marker["complete"]:
            raise area.AreaError(f"{candidate} の試験データがありません。"
                                 "先に prepare を実行してください。")
        path = area.resolve_inside(args.out, f"{candidate}/search/memos-100k.sqlite3")
        if path.exists():
            print(f"{candidate}: 作成済みのファイルを照合します")
        else:
            seconds = search_db.create(path)
            print(f"{candidate}: 100,000 件を作成（{seconds:.2f} 秒）")
        for row in search_db.verify(path):
            print(f"  {row['term']}: {row['count']:,} 件、ID 集合が一致（{row['query_ms']:.1f} ms）")
        print(f"  SQLite {sqlite3.sqlite_version}、部分一致（instr）、"
              f"{path.stat().st_size:,} バイト")
    return 0


def cmd_check_ids(args: argparse.Namespace) -> int:
    try:
        ids = [int(line) for line in args.file.read_text(encoding="utf-8-sig").split()]
    except ValueError:
        raise search_db.SearchDataError("ID は 1 行に 1 つの整数で書いてください") from None
    search_db.check_ids(args.term, ids)
    print(f"PASS 「{args.term}」 {len(ids):,} 件、ID 集合が一致")
    return 0


def cmd_verify(args: argparse.Namespace) -> int:
    failed = 0
    for candidate in _candidates(args.candidate):
        print(f"{candidate}（段階: {args.stage}）")
        for name, ok, detail in area.verify(args.out, candidate, args.stage):
            failed += not ok
            print(f"  {'PASS' if ok else 'FAIL'} {name}: {detail}")
        conflicts = area.find_conflicts(args.out, candidate)
        if conflicts:
            print(f"  注意 競合ファイルが {len(conflicts)} 件残っています（検索とメモの件数には"
                  "含めていません）。元のファイルと見比べてください。")
            for name in conflicts:
                print(f"    {name}")
    return 1 if failed else 0


def cmd_clean(args: argparse.Namespace) -> int:
    names = area.clean(args.out, args.yes)
    if not names:
        print("片付けるものはありません")
    elif args.yes:
        print("試験領域を片付けました")
    else:
        print(f"次の {len(names)} 件を削除します。まだ何も消していません。"
              "実行するには --yes を付けてください。")
        for name in names:
            print(f"  {name}")
    return 0


def main(argv: list[str] | None = None) -> int:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure") and not stream.isatty():
            stream.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description="apeiron 試作用の架空データ")
    commands = parser.add_subparsers(dest="command", required=True)

    def add(name: str, handler, text: str, candidate: bool = True) -> argparse.ArgumentParser:
        command = commands.add_parser(name, help=text, description=text)
        command.add_argument("--out", type=Path, default=DEFAULT_OUT,
                             help="試験領域の場所（既定はリポジトリ内の work）")
        if candidate:
            command.add_argument("--candidate", choices=(*area.CANDIDATES, "both"),
                                 default="both")
        command.set_defaults(handler=handler)
        return command

    add("prepare", cmd_prepare, "写真・メモ・ノートの試験データを用意する").add_argument(
        "--photos", type=Path, help="実機測定用の RAW フォルダ（名前と大きさだけを読む）")
    add("search-db", cmd_search_db, "検索用 10 万件の SQLite を作り、照合する")
    add("verify", cmd_verify, "操作後の記録を照合する").add_argument(
        "--stage", choices=area.STAGES, default="initial")
    add("clean", cmd_clean, "試験領域を片付ける", candidate=False).add_argument(
        "--yes", action="store_true", help="実際に削除する")
    ids = commands.add_parser("check-ids", help="アプリが出した検索結果の ID を照合する")
    ids.add_argument("--term", required=True)
    ids.add_argument("--file", type=Path, required=True)
    ids.set_defaults(handler=cmd_check_ids)

    args = parser.parse_args(argv)
    try:
        return args.handler(args)
    except (area.AreaError, search_db.SearchDataError) as error:
        print(f"中止: {error}", file=sys.stderr)
    except OSError as error:
        print(f"中止: ファイルを読み書きできません（{error.strerror}）。空き容量、"
              "書き込み権限、試作アプリが開いたままでないかを確かめ、"
              "同じコマンドをもう一度実行してください。", file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main())
