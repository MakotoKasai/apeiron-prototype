# K04 の計測ログと集計

長い原稿での日本語入力の応答を、短い原稿と比べます。操作は[共通シナリオ](../../shared/scenarios/knowledge-work.md)にあります。

**B 系の集計とは別です。** `summarize.py` に K04 のログを渡しても、`k04_summarize.py` に B 系のログを渡しても、列名の違いで止まります。B04 の 100 ms の判定や、95 パーセンタイルでの順位付けには使いません。

`sample/` の値は**すべて作り物**です。見やすいように、変換中の対象を 3 打に減らしてあります。

## 使い方

~~~powershell
# 架空のログを集計する
py benchmarks/k04_summarize.py benchmarks/k04/sample/trials-initial-synthetic.csv benchmarks/k04/sample/trials-retest-synthetic.csv --plan benchmarks/k04/sample/plan-synthetic.csv

# 実測を集計する（初回と再測定のログを全部渡す）
py benchmarks/k04_summarize.py local/k04-avalonia.csv local/k04-avalonia-retest.csv local/k04-tauri.csv --out local/k04-summary.csv

# 試行ごとの代表値と、採用した値の出所を出す
py benchmarks/k04_summarize.py local/k04-avalonia.csv local/k04-tauri.csv --values --out local/k04-values.csv
~~~

架空のログの結果は[集計例](sample/summary-synthetic.csv)と[試行ごとの例](sample/values-synthetic.csv)と同じになります。作り直すときは `py benchmarks/k04_sample.py` を実行します。

## 測定計画

[plan.csv](plan.csv) のとおり、1 候補あたり 2 原稿 × 3 位置 × 3 回 ＝ 18 試行です。各試行から、変換中と確定時の代表値を 1 つずつ、計 36 個を取ります。対象の打鍵は、変換中が 40 打、確定時が 1 打です。

**実測（`measured`）は、この計画でだけ集計できます。** `--plan` で指定した計画の試行数か打鍵数が 1 か所でも違えば、違う場所を示して止まります。短縮した計画は、架空のログ（`synthetic`）専用です。

## 計測ログの列

1 行が、対象の打鍵 1 回です。UTF-8 で、1 行目に列名を下の順に書きます。

| 列 | 値 |
| --- | --- |
| `data_origin` | `synthetic`（架空）/ `measured`（実測） |
| `candidate` | `avalonia` / `tauri` |
| `commit` | 候補のコミット |
| `build` | `release` / `debug` |
| `os` | 例 `Windows 11 25H2` |
| `ime` | 日本語入力の名前と版。英数字と空白、`.` だけ。例 `ATOK 36.0.5` |
| `display_scale` | 表示倍率（%） |
| `interval_ms` | キーの間隔。標準は `500` |
| `start_event`・`end_event` | 開始と終了に使った実際のイベントの名前 |
| `manuscript` | `short` / `long` |
| `position` | `head` / `middle` / `end` |
| `trial` | 試行番号。位置ごとに 1〜3 |
| `measurement` | `initial`（初回）/ `retest-1`（再測定） |
| `stage` | `composing`（変換中）/ `committed`（確定時） |
| `op` | 操作順。試行の中で対象の打鍵に付ける番号。1〜40 が変換中、41 が確定 |
| `status` | `ok` / `missing`（欠測） |
| `reason` | `ok` なら `none`。欠測なら下の理由 |
| `response_ms` | 応答時間。欠測では空にする。0 は受け付けない |

| `reason` | 意味 |
| --- | --- |
| `not_recorded` | 記録が残らなかった。行がない打鍵も、集計ではこれとして扱う |
| `not_drawn` | 次の打鍵までに描画されなかった |
| `wrong_text` | 対応する文字と違う文字が出た |
| `interrupted` | ほかのアプリなどの割り込みで測れなかった |
| `aborted` | 手順どおりに進められず、途中でやめた |

キー名、キーコード、入力した文字、写真、パスの列はありません。列を加えたログは受け付けません。

## 集計の決まり

- **変換中の代表値**は、試行内の対象の全打鍵の最大値です。12、48、19 ms なら 48 ms です。**確定時の代表値**は、最後の確定操作 1 回の値です。
- 位置別に 3 つの値を並べ、原稿・段階ごとの 9 つの値から中央値と最大値を出します。1〜9 ms なら中央値は 5 ms、最大値は 9 ms です。
- 同じ候補の中では、コミットから `end_event` までの条件が 1 つでも違えば止まります。両候補の間では、`commit` と `end_event` だけは違ってかまいません。`end_event` が違うときは「注意」を出します。
- 重複、計画にない試行や打鍵、決めた値以外があれば、行番号を示して止まります。

| `state` | 意味 |
| --- | --- |
| `complete` | 9 つの値がそろった |
| `pending` | 欠測があり、まだ再測定していない。中央値と最大値は空 |
| `unmeasurable` | 再測定でも欠けた（測定不能）。中央値と最大値は空。それ以上は測り直さない |

欠測の場所と理由は `gaps` に `位置:試行番号:理由` の形で出ます。再測定でも欠けたときは `初回の理由>再測定の理由` です。ほかの原稿と段階の集計は続けます。

## 再測定

1. 初回のログはそのまま残す。再測定は別のファイルに、`measurement` を `retest-1` として、対象の全打鍵を記録する
2. 初回のログと再測定のログを、両方とも集計に渡す
3. 欠けていた段階だけが再測定の値になる。初回に有効だった段階は、再測定のほうが速くても初回の値を使う

打鍵の一部だけを再測定の値で埋めることはしません。欠測のない試行の再測定、2 回目以降の再測定、対応する初回の記録がない再測定は受け付けません。どの値を採用したかは、`--values` の `source` で確かめられます。

**初回の試行が丸ごと残らなかったとき**は、初回のログを書き換えず、別のファイルに欠測の行を 1 行書いて一緒に渡します。その試行の条件に `measurement=initial`、`stage=composing`、`op=1`、`status=missing`、`reason=not_recorded` を付けます。
