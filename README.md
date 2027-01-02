# apeiron-prototype

apeiron の技術候補を比較するための試作と検証

撮影から戻って写真を見比べ、撮影メモを直し、選んだ理由をノートに書く。この流れを Avalonia 版と Tauri 版で同じように作り、操作感、記録の安全さ、作者が後から直せるかを比べます。

今あるのは、両方で使う**共通部分**と、[Avalonia 版の最小構成](avalonia/README.md)です。Tauri 版はまだありません。コードは原則として使い捨てで、本体に使う場合は改めてレビューします。

| 場所 | 内容 |
| --- | --- |
| [shared/schema.md](shared/schema.md) | 試作用の ID、ファイルの形式、画像の配置 |
| [shared/test-data/](shared/test-data/README.md) | 架空の写真・メモ・ノートと、検索用 10 万件の生成 |
| [shared/scenarios/](shared/scenarios/README.md) | 22 件の共通シナリオと、知的生産環境の 5 件（K01〜K05） |
| [benchmarks/](benchmarks/README.md) | 計測ログの形式、集計、架空のログ |
| docs/ | [実機測定票](docs/measurement-sheet.md)、[日本語入力の確認票](docs/ime-check.md)、[通信の確認手順](docs/network-check.md)、[K01〜K05 の確認票](docs/k-check.md)、[共通ツール](docs/tools.md)、報告（[Avalonia](docs/reports/avalonia.md)・[Tauri](docs/reports/tauri.md)） |

設計は [apeiron-concept の fd1604b](https://github.com/MakotoKasai/apeiron-concept/tree/fd1604b74c442acfd5b82618ffabee1fb1e64f9f) を基準にしています。K01〜K05 の部分だけは [a2790ab](https://github.com/MakotoKasai/apeiron-concept/tree/a2790ab11745d94dd5dcb96642d090b90b005932) が基準です。

## 必要なもの

- Windows 11 25H2 以降（共通部分だけなら Linux でも動きます）
- Python 3.12 以降。追加のライブラリは不要です
- Git（ZIP でダウンロードする場合は不要）
- 空き容量 約 10 MB

## 準備

Python がなければ、[公式サイトの Python install manager](https://www.python.org/downloads/latest/pymanager/) を入れてから、PowerShell で次を実行します。

~~~powershell
py install 3.14
py --version
~~~

続けて、このリポジトリを取得します。以降のコマンドは、すべてこのフォルダの中で実行します。

~~~powershell
git clone https://github.com/MakotoKasai/apeiron-prototype.git
cd apeiron-prototype
~~~

## 実行

~~~powershell
# 1. 写真・メモ・ノートを、候補ごとに作る
py shared/test-data/testdata.py prepare

# 2. 検索用の 10 万件を作り、件数と ID を照合する
py shared/test-data/testdata.py search-db

# 3. 作ったデータを照合する
py shared/test-data/testdata.py verify

# 4. 架空の計測ログを集計する
py benchmarks/summarize.py benchmarks/sample/trials-synthetic.csv --plan benchmarks/sample/plan-synthetic.csv
~~~

**期待結果**

- 1 で、`work/avalonia/` と `work/tauri/` に 12 件ずつできる
- 2 で、「光」10,000 件、「構図」4,000 件、「食後の」2,000 件、「海岸」0 件が、どちらも「ID 集合が一致」と出る
- 3 で、すべての行が `PASS` になる
- 4 で、[集計例](benchmarks/sample/summary-synthetic.csv)と同じ内容が表示される。架空のログにはわざと欠落を入れてあるため、「注意」も表示される

自動試験は次の 2 つです。どちらも最後に `OK` と出れば成功です。Windows でリンクを作る権限がない場合は、リンクを使う 7 件だけが理由付きで省略され、`OK (skipped=7)` と出ます。

~~~powershell
py -m unittest discover -s shared/test-data/tests
py -m unittest discover -s benchmarks/tests
~~~

## もう一度実行する・やり直す

- **もう一度実行する**　同じコマンドをそのまま実行できます。用意が済んだ候補には何も書き込まず、変更したファイルと見つからないファイルを一覧にします。重複はしません。
- **途中で止まったとき**　表示された原因を直し、同じコマンドを実行します。足りない分だけを作ります。
- **最初の状態に戻す**　下の「片付け」の後で、もう一度 `prepare` を実行します。

| 表示 | やり直し方 |
| --- | --- |
| この道具が作ったものではないファイルがあります | `--out` に空の場所を指定する。例 `prepare --out D:\apeiron-test` |
| 前回と写真の指定が違います | 別の `--out` を指定するか、片付けてから実行する |
| ファイルを読み書きできません | 空き容量と書き込み権限を確かめ、試作アプリを閉じてから実行する |
| 想定外のファイルかリンクがある | 表示された名前を確かめ、別の場所へ移してから片付ける |
| `verify` が「試験領域にリンクが…」で止まる | リンク先は調べていない。表示されたリンクを取り除いてから、もう一度実行する |
| 検索用データの件数か ID が合わない | 変更された可能性があります。片付けて作り直す |

`--out` を指定したときは、ほかのコマンドにも同じ `--out` を付けます。

## 片付け

~~~powershell
# 消すものを確かめる（まだ消えません）
py shared/test-data/testdata.py clean

# 実際に消す
py shared/test-data/testdata.py clean --yes
~~~

消すのは、目印のファイルがある試験領域の中の、試験用と決めた名前のファイルだけです。

- **想定外のファイルやリンクが 1 件でもあれば、何も消さずに止まります。** 写真の形式や、下位のフォルダの中かどうかは問いません。表示された名前を確かめ、別の場所へ移してからやり直してください。自分で加えたノートも対象です。
- **`sample.conflict-1.md` のような競合ファイルは、保存が競合したときの編集内容です。** 残っている間は片付けません。元のファイルと見比べ、必要な内容を試験領域の外へ移してください（[規則](shared/schema.md)）。
- 確認だけのときも `--yes` を付けたときも、毎回点検します。
- 見本のメモやノートを**同じ名前のまま**書き換えた内容は消えます。残したいものは先に移してください。

## K01〜K05 の試験をする場合

原稿は、通常の `work/` とは別の `work-k/` に作ります。上のコマンドは `work-k/` に触れません。

~~~powershell
py shared/test-data/testdata.py k-prepare
py shared/test-data/testdata.py k-verify
py benchmarks/k04_summarize.py benchmarks/k04/sample/trials-initial-synthetic.csv benchmarks/k04/sample/trials-retest-synthetic.csv --plan benchmarks/k04/sample/plan-synthetic.csv
py shared/test-data/testdata.py k-clean
py shared/test-data/testdata.py k-clean --yes
~~~

操作、K04 の原稿を試行ごとに戻す方法、止まったときのやり直し方は[共通シナリオ](shared/scenarios/knowledge-work.md)にあります。

## 実機測定用の RAW を使う場合

候補の配布物ができてから使います。写真は元の場所ではなく、**測定用にコピーしたフォルダ**を指定します。

~~~powershell
py shared/test-data/testdata.py prepare --out D:\apeiron-test --photos D:\apeiron-raw-copy
~~~

ファイルの名前と大きさだけを読み、写真には書き込みません。共通の並び順で先頭の 3 枚を A・B・C とし、A と B に架空のメモを付けます。フォルダの場所と写真の名前が試験領域に記録されるので、試験領域は公開しないでください。

## 公開しないもの

実際の写真、RAW、撮影メモ、ノート、録画、個人のパスは、コミット、Issue、PR、ログに入れません。`work/`、`work-k/`、`local/`、主なカメラの RAW（ARW・DNG・NEF・CR3 など）と動画の拡張子は Git の対象外にしてあります。一覧にない形式もあるので、コミットの前に差分を確かめてください。

## ライセンス

[Apache License 2.0](LICENSE)
