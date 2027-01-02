# 計測ログと集計

両候補は、同じ形式の CSV を書き出します。ここは B01〜B05 の説明です。長文の日本語入力（K04）は、別の形式と集計を使います（[k04/](k04/README.md)）。

[集計処理](summarize.py)が条件ごとに中央値と 95 パーセンタイルを計算します。

`sample/` の値は**すべて作り物**で、どちらの候補の性能も表しません。`data_origin` が `synthetic` の行は架空、`measured` の行は実測です。

## 使い方

~~~powershell
# 架空のログを集計して表示する
py benchmarks/summarize.py benchmarks/sample/trials-synthetic.csv --plan benchmarks/sample/plan-synthetic.csv

# 実測を集計して保存する（local は Git の対象外。既にある名前には上書きしない）
py benchmarks/summarize.py local/avalonia.csv local/tauri.csv --photos 150 --out local/summary.csv

# 3 回の再表示をまとめ、全試行で集計する（応答目標の判定にはこちらを使う）
py benchmarks/summarize.py local/avalonia.csv local/tauri.csv --photos 150 --pool-runs --out local/summary-pooled.csv

# 計測の前に、両候補が取り出した JPEG が同じかを照合する
py benchmarks/compare_extracts.py local/avalonia-extract.csv local/tauri-extract.csv
~~~

`--photos` には、測定に使った写真の枚数を指定します。B03 の予定回数（枚数 − 1）の照合に使います。

## 測定計画との照合

[plan.csv](plan.csv) に、条件ごとに何回測るか（`runs`）と、1 回あたりの試行数（`trials`）を書いてあります。[実機測定票](../docs/measurement-sheet.md)と同じ内容です。集計では、計測ログを必ずこの計画と照らします。

- 再表示の `os_cache` が `warm` でない記録は、行番号を示して止まります。自動で `warm` に直すことはしません。
- B04 は SSD・再表示・先読み 2・上限 5、B05 は SSD・再表示に固定しています。違う値があれば、列の名前と計画の値を示して止まります。
- 計画にない条件、計画を超える `run`、計画と違う `planned_trials` があれば、集計せずに止まります。条件の書き間違いを見つけるためです。
- `--pool-runs` でまとめるとき、計画にあって記録のない `run` は、その回の全試行を `missing` に数えます。例えば 20 入力 × 3 回のうち run 2 がなければ、`missing` は 20、`missing_runs` は `2`、`target` は `incomplete` です。
- 初回測定や録画のように 1 回だけの条件では、1 回で足ります。`--pool-runs` を付けない集計では、`run` ごとにその回だけで判定します。
- 記録がまったくない条件は行にできないため、画面に「注意」として一覧にします。

計画の `*` は指定なし、`app` は 2 つの候補、`photos-1` は写真の枚数 − 1 です。`scenario` には `*` を使えません。`B01`〜`B05` のどれかを書きます。`runs` と `trials` にも `*` は使えません。別の計画を使うときは `--plan` で指定します。

## 計測ログの列

1 行が 1 回の試行の 1 つの計測点です。文字コードは UTF-8、1 行目は列名、列の順番は下の表のとおりです。該当しない値は、表に `none` とあるものは `none`、それ以外は空にします。

| 列 | 値 |
| --- | --- |
| `data_origin` | `synthetic` / `measured` |
| `candidate` | `avalonia` / `tauri` / `photo-mechanic` |
| `commit` | 候補のコミット。Photo Mechanic は `none` |
| `build` | `release`（配布物）/ `debug` |
| `os` | 例 `Windows 11 25H2` |
| `display_scale` | 表示倍率（%）。例 `125` |
| `view_px` | 画像を表示する領域の大きさ。例 `1280x856`。画像を使わなければ `none` |
| `drive` | RAW の置き場所 `ssd` / `hdd`。B05 では試験領域と検索用データベースの置き場所 |
| `phase` | `initial`（初回）/ `redisplay`（再表示） |
| `os_cache` | `after_reboot`（PC を再起動した直後）/ `warm`（写真を一巡表示し、アプリを起動し直した。B05 では一巡のときに 4 語も各 1 回検索する）/ `unknown`。**再表示では `warm` だけを受け付ける。** 再起動直後も空とは限らない |
| `run` | 同じ条件での何回目か。1 から |
| `scenario`・`metric` | 下の「計測イベント」 |
| `method` | `internal`（アプリ内の時計）/ `video`（録画） |
| `end_event` | 終了とみなした実際のイベントの名前。描画の完了を直接取れない場合も、代わりに使ったものを書く。B04 では 4 条件で同じものを使う |
| `prefetch` | 前後に先読みする枚数。標準は `2`、なしは `0`。不明は `unknown` |
| `cache_limit` | 拡大用のデコード済み画像の上限。表示中を含め `5`。不明は `unknown` |
| `input_mode` | `auto`（一定間隔の自動入力）/ `hold`（長押し相当）/ `single`（1 回ずつ）/ `none` |
| `repeat_ms` | 入力の間隔。標準は `500`、長押しは設定した反復間隔。なければ `none` |
| `initial_delay_ms` | 長押しで反復が始まるまでの時間。それ以外は `none` |
| `input_kind` | B04 だけ `composing`（変換中）/ `committed`（確定時）。ほかは `none` |
| `image_loading` | 計測中に画像を読み込んでいたか。`yes` / `no` |
| `planned_trials` | その条件と `run` で予定した回数。記録が欠けたことを見つけるために使う |
| `trial` | 何回目の試行か。1 から `planned_trials` まで |
| `status` | `ok` / `undrawn`（描画されなかった）/ `failed`（エラーか、結果が正しくない） |
| `started_ms`・`ended_ms` | `internal` だけ。同じ時計で測った開始（実際の受領時刻）と終了。`ok` 以外では終了を空にする |
| `frames`・`fps` | `video` だけ。キーの押下が見えたコマから表示までのコマ数と、撮影時の fps |

写真の名前、パス、撮影情報、入力した本文の列はありません。決めた値以外は読み込み時に拒否します。

## 計測イベント

| ID | 開始 | `metric` と終了 |
| --- | --- | --- |
| B01 | 起動操作 | `first_response` 最初の操作への応答、`init_done` 初期処理の完了 |
| B02 | フォルダ選択の確定 | `first_photo` 最初の写真の表示、`operable` 一覧を操作できる、`all_loaded` 読み込み完了 |
| B03 | キー入力の受領 | `photo_drawn` 該当する画像の描画 |
| B04 | 入力イベントの受領 | `text_drawn` 対応する文字の描画 |
| B05 | 検索の実行 | `query_done` 問い合わせの完了、`result_drawn` 先頭の結果か 0 件の表示。試行 1〜5 は「光」、6〜10 は「構図」、11〜15 は「食後の」、16〜20 は「海岸」。準備の検索は記録しない |

次の写真へ移ったために描画されなかった回は `undrawn` です。入力し直した別の試行の描画で埋めません。

## 集計の決まり

- `planned_trials` より前の列（`run` まで含む 22 列）が 1 つでも違えば、別の行に分けます。`--pool-runs` を付けたときだけ `run` をまとめます。
- **中央値**　件数が偶数なら、中央の 2 つの平均です。
- **95 パーセンタイル**　小さい順に並べた `ceil(0.95 × 有効件数)` 番目です。20 件中 1 件だけ 101 ms なら 100 ms、2 件なら 101 ms になります。
- **録画**　`コマ数 × 1000 ÷ fps` で ms に直します。アプリ内の計測とは混ぜません。
- **件数**　`attempts` は記録した回数、`valid` は時間が取れた回数、`failed` は失敗、`undrawn` は未描画、`missing` は計画に対して足りない回数です。未描画と失敗を 0 ms にはしません。有効な件数が 0 なら、時間は空になります。
- `runs` は記録のある `run` の数、`planned_runs` は計画の数、`missing_runs` は記録のない `run` の番号です。

`target` は応答目標との比較で、B03 の `photo_drawn` と B04 の `text_drawn` だけに入ります。採用の必須条件の合否や点数ではありません。

| 値 | 意味 |
| --- | --- |
| `met` | 目標内で、欠けた回がない |
| `not_met` | 目標を超えた |
| `incomplete` | 有効な値は目標内だが、未描画・失敗・不足がある。達成とは扱わない |
| `not_measurable` | 有効な値がない |

**B04 の総合判定**　`--pool-runs` を付けると、4 条件を通した機械判定も画面に出します。4 条件すべてが `met` で、コミット・ビルド・OS・表示の条件・終了イベント（`end_event`）がそろっているときだけ `met` です。条件の記録がない場合と、そろっていない列がある場合は `incomplete` になり、理由に条件か列の名前を示します。CSV には条件ごとの行だけを書きます。

**機械判定は、渡されたログだけを見た結果です。** 差し替える前の未描画や外乱は分かりません。最終判定は、[実機測定票](../docs/measurement-sheet.md)の 10 章で元のログを確かめてから書きます。同じ回の元のログと再測定のログを両方渡すと、重複として止まります。

## 抽出結果の一覧

`compare_extracts.py` に渡す CSV の列は `index,status,width,height,sha256` です。`index` は共通の並び順で 1 からの番号、`status` は `ok` か `missing`、`sha256` は取り出した JPEG のバイト列のハッシュ（小文字）です。写真の名前は書きません。

## 架空のログを作り直す

条件は [make_sample.py](make_sample.py) にあります。`py benchmarks/make_sample.py` で `sample/` の 4 ファイルを作り直します。
