# 共通シナリオ

両候補で同じ手順を実施するための一覧です。元の定義は[実装仕様書](https://github.com/MakotoKasai/apeiron-concept/blob/d01f9ac9a646d244f1a948518ae5e848aaaf577e/development/prototype-spec.md)にあり、ここでは使うデータ、担当、今回確かめた範囲を対応付けます。食い違いを見つけたら実装仕様書を優先し、作者に知らせます。

| 分類 | ID | 内容 |
| --- | --- | --- |
| [操作](operations.md) | P01〜P06 | 写真を見比べ、メモを直し、ノートを書く |
| [必須条件](gates.md) | G01〜G07 | 採用に必要な 7 条件 |
| [性能](performance.md) | B01〜B05 | 起動、一覧、切り替え、入力、検索の速さ |
| [保守性](maintainability.md) | M01〜M04 | 同じ変更を加えたときの分かりやすさ |

## 読み方

- **事前状態**　特に書いていなければ、`prepare` の直後です。G と M の異常系は、試験領域の複製で行います。
- **担当**　Claude は自動試験と GitHub Actions、作者は Windows の実機、ChatGPT は結果の比較レビューです。
- **今回検証できる範囲**　共通部分の PR で確かめられることです。アプリがまだないため、22 件とも**アプリとしての結果は `NOT TESTED`** です。

結果は[候補別の報告](../../docs/reports/)に `PASS`・`FAIL`・`NOT TESTED`・`BLOCKED` で記入します。
