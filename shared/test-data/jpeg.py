"""架空の写真を作る最小の JPEG 生成器（標準ライブラリだけで動く）。

8×8 画素の升目を 1 色ずつ塗るだけのベースライン JPEG を書き出す。
同じ引数からは必ず同じバイト列ができるので、両候補の入力をそろえられる。
"""

from __future__ import annotations

import struct

BLOCK = 8

# 5×7 の文字。写真を目で見分けるために大きく描く。
GLYPHS = {
    "A": ["01110", "10001", "10001", "11111", "10001", "10001", "10001"],
    "B": ["11110", "10001", "10001", "11110", "10001", "10001", "11110"],
    "C": ["01110", "10001", "10000", "10000", "10000", "10001", "01110"],
    "S": ["01111", "10000", "10000", "01110", "00001", "00001", "11110"],
}


class _BitWriter:
    def __init__(self) -> None:
        self.out = bytearray()
        self.acc = 0
        self.bits = 0

    def write(self, value: int, length: int) -> None:
        self.acc = (self.acc << length) | value
        self.bits += length
        while self.bits >= 8:
            self.bits -= 8
            byte = (self.acc >> self.bits) & 0xFF
            self.out.append(byte)
            if byte == 0xFF:
                self.out.append(0x00)  # マーカーと区別するための詰め物
            self.acc &= (1 << self.bits) - 1

    def finish(self) -> bytes:
        if self.bits:
            pad = 8 - self.bits
            self.write((1 << pad) - 1, pad)
        return bytes(self.out)


def _segment(marker: int, payload: bytes) -> bytes:
    return struct.pack(">BBH", 0xFF, marker, len(payload) + 2) + payload


def _exif_orientation(orientation: int) -> bytes:
    tiff = b"MM\x00\x2a" + struct.pack(">IH", 8, 1)
    tiff += struct.pack(">HHIHH", 0x0112, 3, 1, orientation, 0)
    tiff += struct.pack(">I", 0)
    return _segment(0xE1, b"Exif\x00\x00" + tiff)


def encode(rows: list[list[tuple[int, int, int]]], orientation: int = 1) -> bytes:
    """升目ごとの RGB（rows[y][x]）を JPEG にする。画像の大きさは升目の数の 8 倍。"""
    height, width = len(rows), len(rows[0])
    out = bytearray(b"\xff\xd8")
    if orientation != 1:
        out += _exif_orientation(orientation)
    # 直流成分の量子化を 8 にすると、係数がちょうど「画素値 − 128」になる。
    out += _segment(0xDB, b"\x00" + bytes([8] + [1] * 63))
    out += _segment(
        0xC0,
        struct.pack(">BHHB", 8, height * BLOCK, width * BLOCK, 3)
        + bytes([1, 0x11, 0, 2, 0x11, 0, 3, 0x11, 0]),
    )
    # 直流: 桁数 0〜8 を 4 ビットの符号にする。交流: 「以降すべて 0」の 1 種類だけ。
    out += _segment(0xC4, b"\x00" + bytes([0, 0, 0, 9] + [0] * 12) + bytes(range(9)))
    out += _segment(0xC4, b"\x10" + bytes([1] + [0] * 15) + b"\x00")
    out += _segment(0xDA, bytes([3, 1, 0, 2, 0, 3, 0, 0, 63, 0]))

    bits = _BitWriter()
    previous = [0, 0, 0]
    for row in rows:
        for r, g, b in row:
            ycc = (
                round(0.299 * r + 0.587 * g + 0.114 * b) - 128,
                round(-0.168736 * r - 0.331264 * g + 0.5 * b),
                round(0.5 * r - 0.418688 * g - 0.081312 * b),
            )
            for i, value in enumerate(ycc):
                value = max(-128, min(127, value))
                diff = value - previous[i]
                previous[i] = value
                size = abs(diff).bit_length()
                bits.write(size, 4)
                if size:
                    bits.write(diff if diff > 0 else diff + (1 << size) - 1, size)
                bits.write(0, 1)
    out += bits.finish()
    out += b"\xff\xd9"
    return bytes(out)


def sample_photo(letter: str, color: tuple[int, int, int], width: int, height: int,
                 portrait: bool = False) -> bytes:
    """文字入りの架空写真。portrait のときは横長で保存し、向きの情報で縦に見せる。"""
    if width % BLOCK or height % BLOCK:
        raise ValueError("画像の大きさは 8 の倍数にしてください")
    stored_w, stored_h = width // BLOCK, height // BLOCK
    shown_w, shown_h = (stored_h, stored_w) if portrait else (stored_w, stored_h)
    glyph = GLYPHS[letter]
    scale = min(shown_w // 9, shown_h // 11)
    left, top = (shown_w - 5 * scale) // 2, (shown_h - 7 * scale) // 2

    def shown(x: int, y: int) -> tuple[int, int, int]:
        gx, gy = (x - left) // scale, (y - top) // scale
        if 0 <= gx < 5 and 0 <= gy < 7 and glyph[gy][gx] == "1":
            return (245, 245, 240)
        shade = 0.45 + 0.55 * y / (shown_h - 1)
        return tuple(round(c * shade) for c in color)  # type: ignore[return-value]

    rows = []
    for y in range(stored_h):
        if portrait:  # Orientation 6: 保存画像を時計回りに 90 度回すと正立する
            rows.append([shown(stored_h - 1 - y, x) for x in range(stored_w)])
        else:
            rows.append([shown(x, y) for x in range(stored_w)])
    return encode(rows, orientation=6 if portrait else 1)
