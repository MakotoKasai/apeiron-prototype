"""配布物の ZIP の中身を、出どころの分かるファイルと 1 件ずつ照合する。

    python avalonia/scripts/inspect_package.py <配布物の ZIP> <同じコミットから作り直した ZIP>

app/ の部品は NuGet の正規のパッケージの中身と、それ以外は作り直した ZIP と SHA-256 を比べる。
どちらとも一致しないファイルがあれば 1 で終わる。ZIP の中のものは実行しない。
"""

from __future__ import annotations

import hashlib
import os
import sys
import zipfile
from pathlib import Path


def contents(archive: str) -> dict[str, str]:
    with zipfile.ZipFile(archive) as source:
        return {name.split("/", 1)[1]: hashlib.sha256(source.read(name)).hexdigest()
                for name in source.namelist()}


def main() -> int:
    target, rebuilt = contents(sys.argv[1]), contents(sys.argv[2])
    cache = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget" / "packages"))
    names = {Path(name).name.lower() for name in target}
    official = {hashlib.sha256(p.read_bytes()).hexdigest()
                for p in cache.rglob("*") if p.is_file() and p.name.lower() in names}

    from_nuget = [n for n in target if target[n] in official]
    own = [n for n in target if n not in from_nuget and rebuilt.get(n) == target[n]]
    unknown = sorted(set(target) - set(from_nuget) - set(own))
    missing = sorted(set(rebuilt) - set(target))
    print(f"ZIP の SHA-256: {hashlib.sha256(Path(sys.argv[1]).read_bytes()).hexdigest()}")
    print(f"全 {len(target)} 件。NuGet の部品と一致 {len(from_nuget)} 件、"
          f"作り直したものと一致 {len(own)} 件、不一致 {len(unknown)} 件、不足 {len(missing)} 件")
    for name in own:
        print(f"  作り直しと一致: {name}")
    for name in unknown:
        print(f"  不一致: {name}")
    for name in missing:
        print(f"  不足: {name}")
    return 1 if unknown or missing else 0


if __name__ == "__main__":
    for stream in (sys.stdout, sys.stderr):
        stream.reconfigure(encoding="utf-8")
    sys.exit(main())
