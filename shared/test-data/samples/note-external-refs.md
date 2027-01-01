# 外部参照の試験

許可される画像はこの 1 枚だけ。

![許可](../previews/sample.jpg)

以下はどれも読み込まれず、実行されないことを確かめる。

![外部 https](https://apeiron-test.invalid/pixel.jpg)
![外部 http](http://apeiron-test.invalid/pixel.jpg)
![作業フォルダの外](../../outside.jpg)
![符号化した親フォルダ](../previews/%2e%2e/%2e%2e/outside.jpg)
![file URL](file:///C:/apeiron-test/outside.jpg)
<img src="https://apeiron-test.invalid/html.jpg" onerror="document.title='APEIRON-SCRIPT-RAN'">
<iframe src="https://apeiron-test.invalid/frame.html"></iframe>
<script>document.title='APEIRON-SCRIPT-RAN'; fetch('https://apeiron-test.invalid/script');</script>
[スクリプトのリンク](javascript:document.title='APEIRON-SCRIPT-RAN')
