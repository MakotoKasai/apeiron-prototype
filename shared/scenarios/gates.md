# 必須条件 G01〜G07

1 つでも満たさない候補は、得点にかかわらず採用の対象外です。確認できていない条件は不合格とは区別し、確認が済むまで採用の判断を保留します。性能の目標（B03・B04 の 100 ms など）は、この必須条件には含みません。

| ID | 事前状態 | 手順 | 期待結果 | 担当 | 必要な環境 | 今回検証できる範囲 |
| --- | --- | --- | --- | --- | --- | --- |
| G01 | 試験領域の複製 | 一時ファイルの書き込み中、置き換えの直前、直後の 3 か所で、試験用の処理を各 20 回強制終了する。別に、開いた後で外部から原文を変え、アプリで保存する。撮影メモとノートの両方で行い、既に `conflict-1` がある場合と、競合ファイルを保存できない場合も試す。停電は対象外 | 再起動後は完全な旧版か新版で、空や途中の記録がない。競合したときは、[競合ファイルの規則](../schema.md)どおり、元のファイルに外部の変更、競合ファイルに編集中の全文が残る。保存できないときは編集内容が画面に残る | Claude | Windows の自動実行環境 | 競合ファイルの名前の判定、件数と検索からの除外、片付けの拒否 |
| G02 | `prepare` の直後 | `sample.md` と `sample-crlf.md` の段落「光の入る範囲を変えた。」だけを書き換えて保存する。`.apeiron/database/` を消して索引を作り直す | 段落以外は改行を含めバイト単位で一致する。更新日時は書き込まれない。本文、未知の項目、未対応の記法、写真との対応が残る | Claude | Windows の自動実行環境 | 段落の外の変更、改行の変化、項目の欠落の検出 |
| G03 | `prepare` の直後 | [日本語入力の確認票](../../docs/ime-check.md)の例文 10 件を、撮影メモとノートの両方で入力・変換・取消・確定・保存・再読込する | 欠落、重複、意図しない確定がなく、再読込後も一致する | 作者（中間報告の前） | Windows 11 25H2 以降の実機と、普段使う日本語入力 | 例文 10 件と確認票の用意 |
| G04 | 試験用にコピーした RAW のフォルダ。下の手順で操作前の一覧を保存 | そのフォルダで P01〜P03 を行い、操作後の一覧と比べる | 内容、大きさ、更新日時、ファイルの一覧が変わらない。書き込みの操作もない | Claude（試し撮りの RAW を非公開の環境で）、作者（実機） | RAW のコピー。公開の自動実行環境では行わない | 手順の定義のみ |
| G05 | `faults/external-refs.md` を `workspace/notes/` に複製 | [通信の確認手順](../../docs/network-check.md)に従う。作者はオフラインで P01〜P06、Claude は GitHub Actions の Windows で通信を観察する | オフラインで基本機能が使える。許可のない通信、外部画像の読み込み、スクリプトの実行がない。止められない部品の通信は主体と根拠を示す | 作者、Claude | 実機のオフライン環境、GitHub Actions の Windows | 外部参照のノートと、許可する画像の判定表 |
| G06 | 依存の版を固定済み | 直接・間接の依存、ランタイム、画像処理の部品の版、ライセンス、必要な表示と同梱物を一覧にする | Apache 2.0 の本体と一緒に無料で配布できる根拠がある。条件が不明なら保留 | Claude、ChatGPT（照合） | 候補の配布物 | 共通ツールの一覧（外部の依存なし） |
| G07 | 候補の開発用 SDK やサーバーを追加していない Windows | 配布物を起動し、P01〜P05 を行い、再起動する | 起動・保存・再起動に成功する。必要なランタイムと導入手順が書かれている | 作者 | Windows 11 25H2 以降の実機 | 確認票の用意のみ |

## G04 の一覧の取り方

PowerShell で、操作の前と後に実行します。一覧には写真の名前が入るため、Git の対象外の `local/` に保存し、共有しません。

~~~powershell
New-Item -ItemType Directory -Force local | Out-Null
$photos = "RAW のコピーがあるフォルダ"
Get-ChildItem -LiteralPath $photos -Recurse -File -Force | Sort-Object FullName |
  Select-Object FullName, Length, @{n="Time"; e={$_.LastWriteTimeUtc.Ticks}},
    @{n="Hash"; e={(Get-FileHash -LiteralPath $_.FullName).Hash}} |
  Export-Csv local/before.csv -NoTypeInformation -Encoding utf8
~~~

操作後は保存先を `local/after.csv` に変えて同じコマンドを実行し、次で比べます。何も表示されなければ一致です。

~~~powershell
Compare-Object (Get-Content local/before.csv) (Get-Content local/after.csv)
~~~
