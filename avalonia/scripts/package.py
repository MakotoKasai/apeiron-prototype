"""実機確認用の Windows 版配布物（ZIP）を作る。Windows と Linux のどちらでも動く。

    python avalonia/scripts/package.py

local/avalonia-dist/apeiron-avalonia-<コミットの先頭 7 文字>.zip ができる。
"""

from __future__ import annotations

import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

REPOSITORY = Path(__file__).resolve().parents[2]
AVALONIA = REPOSITORY / "avalonia"
DIST = REPOSITORY / "local" / "avalonia-dist"  # local/ は Git と共通試験の対象外
MEASURE = ("avalonia/scripts/measure.py", "benchmarks/summarize.py", "benchmarks/plan.csv",
           "benchmarks/compare_extracts.py", "benchmarks/k04_summarize.py", "shared/test-data/samples/search-expected.json")
RUNTIME_PACK = "microsoft.netcore.app.runtime.win-x64"


def run(*args: str | Path) -> str:
    return subprocess.run([str(a) for a in args], cwd=AVALONIA, check=True, text=True,
                          stdout=subprocess.PIPE, encoding="utf-8").stdout


def packages(app: Path) -> list[tuple[str, str]]:
    """配布物の deps.json に書かれた、外部の部品の名前と版。"""
    deps = json.loads((app / "Apeiron.Prototype.deps.json").read_text(encoding="utf-8"))
    return sorted(tuple(name.split("/")) for name, item in deps["libraries"].items()
                  if item["type"] in ("package", "runtimepack"))


def license_of(folder: Path) -> str:
    nuspec = next(folder.glob("*.nuspec")).read_text(encoding="utf-8-sig")
    found = re.search(r"<license type=\"(\w+)\">([^<]+)</license>", nuspec)
    return "不明" if not found else found[2] if found[1] == "expression" else "同梱の文書を参照"


def write_licenses(app: Path, target: Path) -> None:
    shutil.copytree(AVALONIA / "licenses", target)
    shutil.copy(REPOSITORY / "LICENSE", target / "apeiron-prototype-LICENSE.txt")
    cache = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget" / "packages"))
    lines = ["使っている部品", "", "名前 / 版 / ライセンス", ""]
    for name, version in packages(app):
        folder = cache / name.lower().removeprefix("runtimepack.") / version
        lines.append(f"{name} / {version} / {license_of(folder)}")
        for file in sorted(folder.iterdir()):
            if re.match(r"(licen[sc]e|third-party-notices)", file.name, re.IGNORECASE):
                shutil.copyfile(file, target / f"{name}-{file.stem}.txt")
    lines += ["", ".NET ランタイムのうち coreclr.dll は .NET Library License です。",
              "https://dotnet.microsoft.com/dotnet_library_license.htm",
              "根拠: https://github.com/dotnet/core/blob/main/license-information-windows.md", ""]
    (target / "README.txt").write_text("\n".join(lines), encoding="utf-8")


def main() -> int:
    commit = run("git", "rev-parse", "HEAD").strip()
    if run("git", "status", "--porcelain").strip():
        print("コミットしていない変更があります。配布物とコミットを対応させるため中止しました。",
              file=sys.stderr)
        return 2
    name = f"apeiron-avalonia-{commit[:7]}"
    root = DIST / name
    if DIST.exists():
        shutil.rmtree(DIST)
    app = root / "app"
    run("dotnet", "publish", "src/Apeiron.App", "-c", "Release", "-r", "win-x64",
        "--self-contained", "-o", app)
    write_licenses(app, root / "licenses")
    run(sys.executable, REPOSITORY / "shared/test-data/testdata.py", "prepare",
        "--candidate", "avalonia", "--out", root / "test-area")
    run(sys.executable, REPOSITORY / "shared/test-data/testdata.py", "search-db",
        "--candidate", "avalonia", "--out", root / "test-area")
    for area in ("work-k", "work-k04"):  # K01〜K03 を手で試す領域と、K04 の測定の領域
        run(sys.executable, REPOSITORY / "shared/test-data/testdata.py", "k-prepare",
            "--candidate", "avalonia", "--out", root / area)
    (root / "measure").mkdir()
    for file in MEASURE:
        shutil.copyfile(REPOSITORY / file, root / "measure" / Path(file).name)
    (root / "measure" / "k04").mkdir()
    shutil.copyfile(REPOSITORY / "benchmarks/k04/plan.csv", root / "measure" / "k04" / "plan.csv")
    # K04 の原稿の初期化と照合に使う、共通の道具
    shutil.copytree(REPOSITORY / "shared/test-data", root / "measure" / "testdata",
                    ignore=shutil.ignore_patterns("tests", "__pycache__", "README.md"))
    shutil.copyfile(AVALONIA / "docs" / "author-check.md", root / "README.txt")
    shutil.copyfile(REPOSITORY / "docs" / "ime-check.md", root / "ime-check.txt")
    sdk = run("dotnet", "--version").strip()
    exe_hash = hashlib.sha256((app / "Apeiron.Prototype.dll").read_bytes()).hexdigest()
    (root / "build-info.txt").write_text(
        f"コミット {commit}\n.NET SDK {sdk}\nApeiron.Prototype.dll の SHA-256 {exe_hash}\n"
        "電子署名 なし\n", encoding="utf-8")

    # ビルドした PC のパスが残っていれば、公開しないよう止める
    own = [p for p in root.rglob("*") if p.is_file()
           and (p.parent != app or p.name.startswith("Apeiron."))]
    for file in own:
        data = file.read_bytes()
        for private in {str(REPOSITORY), str(Path.home())}:
            if private.encode() in data or private.encode("utf-16-le") in data:
                print(f"{file.relative_to(root)} にビルド環境のパスが残っています", file=sys.stderr)
                return 1

    archive = DIST / f"{name}.zip"
    with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as target:
        for file in sorted(p for p in root.rglob("*") if p.is_file()):
            target.write(file, file.relative_to(DIST))
    print(archive)
    print(f"{archive.stat().st_size:,} バイト、SHA-256 "
          f"{hashlib.sha256(archive.read_bytes()).hexdigest()}")
    return 0


if __name__ == "__main__":
    for stream in (sys.stdout, sys.stderr):
        stream.reconfigure(encoding="utf-8")
    sys.exit(main())
