"""K01〜K05（知的生産環境の共通試験）の原稿と、操作後の期待値。

操作と期待値の定義は samples/k-*.json、形式と手順は shared/schema.md と
shared/scenarios/knowledge-work.md にある。
"""

from __future__ import annotations

import json
from functools import cache
from itertools import combinations, islice

import area
import jpeg

NOTES = "workspace/notes/"
K01_NOTE = NOTES + "k01-live-preview.md"
K02_NOTE = NOTES + "k02-wiki-link.md"
K03_NOTE = NOTES + "k03-images.md"
OUTSIDE_IMAGE = "outside.jpg"  # notes/ から見て ../../outside.jpg
K04_NOTES = {"short": NOTES + "k04-short.md", "long": NOTES + "k04-long.md"}
K04_PARAGRAPHS = {"short": 3, "long": 200}
K04_LENGTH = 100  # 1 段落のコードポイント数（段落番号を含み、改行を含まない）
POSITIONS = ("head", "middle", "end")
NEWLINES = {"lf": "\n", "crlf": "\r\n"}

_SENTENCES = (
    "窓際の椅子を少し動かした。",
    "机の上には白い皿だけを残した。",
    "奥の壁が暗く沈むまで待った。",
    "光の向きが変わったので立ち位置を直した。",
    "一枚目より二枚目のほうが静かに見える。",
    "影の輪郭は思ったより柔らかい。",
    "人が通り過ぎるのを待ってから撮った。",
    "余白を広げると印象が落ち着いた。",
    "床に映る色も画面に入れることにした。",
    "手前のコップは最後まで迷って外した。",
    "風でカーテンが揺れた。",
    "もう一度、同じ場所から見直した。",
    "並べてみると前後のつながりが弱い。",
    "雨の音だけが残る午後だった。",
    "低い位置から見上げると天井が広く感じられた。",
    "この写真は保留にして翌日また見る。",
)


@cache
def sample(name: str) -> dict:
    return json.loads((area.SAMPLES / f"{name}.json").read_text(encoding="utf-8"))


# ---- K04 の原稿 -----------------------------------------------------------

def _paragraph(number: int) -> str:
    """「001 」のような番号に続けて、文を切らずに合計 100 字になる組み合わせを選ぶ。"""
    head = f"{number:03} "
    start = number * 5 % len(_SENTENCES)
    pool = _SENTENCES[start:] + _SENTENCES[:start]
    found = (head + "".join(chosen) for count in range(4, 9)
             for chosen in combinations(pool, count)
             if len(head) + sum(map(len, chosen)) == K04_LENGTH)
    # 文の並びは 16 段落で一巡するので、巡ごとに違う組み合わせを使う
    return next(islice(found, number // len(_SENTENCES), None))


@cache
def manuscript(kind: str) -> str:
    """段落は空行で区切り、末尾に改行を 1 つ置く。改行は LF。"""
    return "\n\n".join(map(_paragraph, range(1, K04_PARAGRAPHS[kind] + 1))) + "\n"


def insertion_offset(kind: str, position: str) -> int:
    """挿入位置を、改行も 1 と数えた文字数で返す。"""
    paragraphs = K04_PARAGRAPHS[kind]
    if position == "head":
        return 0
    if position == "middle":  # 中央の段落（2／101 段落目）の 50 字の後
        return paragraphs // 2 * (K04_LENGTH + 2) + K04_LENGTH // 2
    return len(manuscript(kind)) - 1  # 最後の段落の末尾。末尾の改行の前


def _insert(text: str, offset: int, added: str) -> str:
    return text[:offset] + added + text[offset:]


# ---- K05 の引用 -----------------------------------------------------------

def quote_lines(text: str, start: int, end: int) -> str:
    """start から end の直前までの選択がかかる行を、1 段引用する参照実装。

    end がちょうど行の先頭なら、その行は含めない。選択が空の場合の動作は決めていない。
    """
    if not 0 <= start < end <= len(text):
        raise ValueError("選択範囲が正しくありません")
    result, position = [], 0
    for line in text.splitlines(keepends=True):
        following = position + len(line)
        if position < end and start < following:
            line = ("> " if line.rstrip("\r\n") else ">") + line
        result.append(line)
        position = following
    return "".join(result)


def quote_note(trailing_newline: bool, newline: str) -> str:
    return f"{NOTES}k05-quote-{newline}{'' if trailing_newline else '-no-final-newline'}.md"


def _quote_text(trailing_newline: bool) -> str:
    text = sample("k05-quote")["text"]
    return text if trailing_newline else text.removesuffix("\n")


# ---- 試験領域に置く内容と、操作後の期待値 ---------------------------------

@cache
def build_files() -> dict[str, bytes]:
    """候補 1 つ分の「相対パス → 内容」。両候補で同じ内容になる。"""
    # 写真とメモは、通常の試験領域と同じものを添える（アプリが作業フォルダを開けるように）
    files = {name: data for name, data in area.build_files(None).items()
             if not name.startswith((NOTES, "faults/"))}
    files[K01_NOTE] = (area.SAMPLES / "note-sample.md").read_bytes()
    for target in sample("k02-links")["targets"]:
        files[f"{NOTES}{target['file']}"] = (
            f"---\nid: \"{target['id']}\"\ntitle: \"{target['title']}\"\n"
            "future_field:\n  labels: [one, two]\n---\n"
            f"# {target['title']}\n{target['body']}\n").encode("utf-8")
    files[K02_NOTE] = (area.SAMPLES / "k02-wiki-link.md").read_bytes()
    files[K03_NOTE] = (area.SAMPLES / "k03-images.md").read_bytes()
    # 範囲外の画像は実在させる。誤って読み込んだときに、欠落と区別できるようにするため
    files[OUTSIDE_IMAGE] = jpeg.sample_photo("B", (170, 50, 50), 800, 600)
    for kind, name in K04_NOTES.items():
        files[name] = manuscript(kind).encode("utf-8")
    for newline, mark in NEWLINES.items():
        for trailing in (True, False):
            files[quote_note(trailing, newline)] = (
                _quote_text(trailing).replace("\n", mark).encode("utf-8"))
    return files


@cache
def states() -> dict[str, tuple[str, bytes]]:
    """「操作後の状態の名前 → （変わるファイル, 保存後の期待値）」。取り消し後は生成時と同じ。"""
    files = build_files()
    result: dict[str, tuple[str, bytes]] = {}

    def after(name: str, relative: str, anchor: str, added: str) -> None:
        text = files[relative].decode("utf-8")
        if text.count(anchor) != 1:
            raise AssertionError(f"挿入位置が 1 か所に決まらない: {name}")
        result[name] = relative, text.replace(anchor, anchor + added).encode("utf-8")

    for name, key, relative in (("k01-markdown", "k01", K01_NOTE), ("k02-links", "k02", K02_NOTE)):
        data = sample(name)
        for case in data["cases"]:
            after(f"{key}-{case['id']}", relative, data["insert_after"], case["inserted"])
    expected = sample("k04-input")["expected"]
    for kind, relative in K04_NOTES.items():
        for position in POSITIONS:
            result[f"k04-{kind}-{position}"] = relative, _insert(
                manuscript(kind), insertion_offset(kind, position), expected).encode("utf-8")
    for case in sample("k05-quote")["cases"]:
        for newline, mark in NEWLINES.items():
            result[f"k05-{case['id']}-{newline}"] = (
                quote_note(case["trailing_newline"], newline),
                case["after"].replace("\n", mark).encode("utf-8"))
    return result
