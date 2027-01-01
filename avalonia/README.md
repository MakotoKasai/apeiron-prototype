# Avalonia 版（試作）

架空の写真に付いた撮影メモと、Markdown のノートを編集・保存する最小構成です。結果は[報告](../docs/reports/avalonia.md)、作者の実機確認は[手順](docs/author-check.md)にあります。

できるのは、写真 A・B・C の表示、撮影メモの本文とノートの原文の編集、手動保存、ノートのプレビューまでです。RAW、検索、計測はまだありません。

## 動かす

必要なもの：.NET SDK 10.0.1xx（[global.json](global.json) で固定）と、試験データを作る Python 3.12 以降。配布物を使うだけなら、どちらも不要です。

~~~powershell
py shared/test-data/testdata.py prepare --candidate avalonia
dotnet run --project avalonia/src/Apeiron.App -- --workspace work/avalonia/workspace
~~~

開けるのは、`prepare` が作った試験領域の `avalonia/workspace` だけです。Tauri 用の領域や、ほかのフォルダは開きません。

## 試験する

~~~powershell
cd avalonia
dotnet build -c Release
dotnet tests/Apeiron.Tests/bin/Release/net10.0/Apeiron.Tests.dll
~~~

`--filter-class Apeiron.Tests.SaveTests` で保存の中断と競合だけを動かせます。Windows 以外では、Windows の窓とファイルの排他を使う 5 件を省略します。

## 配布物を作る

~~~powershell
py avalonia/scripts/package.py
~~~

`local/avalonia-dist/` に ZIP ができます。変更をコミットしていないと中止します。受け取った ZIP の中身は、`py avalonia/scripts/inspect_package.py <ZIP> <作り直した ZIP>` で、NuGet の部品と作り直したものに照合できます。通信の観察（[observe.ps1](scripts/observe.ps1)）は GitHub Actions の Windows だけで動かします。

## 読む順番

| 場所 | 役割 |
| --- | --- |
| [MainWindow.axaml.cs](src/Apeiron.App/MainWindow.axaml.cs) | 画面。一覧の切り替え、保存ボタン、閉じる前の確認 |
| [EditSession.cs](src/Apeiron.Core/EditSession.cs) | 開いている 1 件の未保存の判定と保存 |
| [SafeFile.cs](src/Apeiron.Core/SafeFile.cs)・[SaveLock.cs](src/Apeiron.Core/SaveLock.cs) | 一時ファイルからの置き換え、外部の変更の回収、競合ファイルの作成と、保存を 1 つずつに限る仕組み |
| [RecordDocument.cs](src/Apeiron.Core/RecordDocument.cs)・[TextCodec.cs](src/Apeiron.Core/TextCodec.cs) | 編集しない部分と改行を、バイト単位で保つ |
| [Workspace.cs](src/Apeiron.Core/Workspace.cs)・[RecordIndex.cs](src/Apeiron.Core/RecordIndex.cs) | 正本の読み取りと、作り直せる索引 |
| [PreviewImages.cs](src/Apeiron.Core/PreviewImages.cs)・[NotePreview.cs](src/Apeiron.App/NotePreview.cs) | 表示してよい画像の判定と、プレビュー |
| [ImeReconversion.cs](src/Apeiron.App/ImeReconversion.cs) | Avalonia にない、確定後の再変換への対応 |
| [ImeClause.cs](src/Apeiron.App/ImeClause.cs) | 技術検証：変換中の、操作中の文節の表示 |
