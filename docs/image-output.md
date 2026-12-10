# 画像保存先の設定（DLL 0.6.2 以降）

既定では `%LOCALAPPDATA%\BveDevBridge\images` に保存されます。スクリーンショット・巡回一覧・差分画像は同じ専用ディレクトリを使用します。

## 永続設定

BVE を閉じ、Windows PowerShell で次のように設定します（例）。

```powershell
[Environment]::SetEnvironmentVariable('BVE_DEV_BRIDGE_IMAGE_DIR', 'D:\BveQA\images', 'User')
```

BVE と BVE を起動するクライアントを完全に終了し、設定を継承する新しいプロセスから起動します。環境変数を継承していない既存の PowerShell から起動する場合は、同じ PowerShell で次も実行します。

```powershell
$env:BVE_DEV_BRIDGE_IMAGE_DIR = 'D:\BveQA\images'
```

このプロセス変数だけの設定でも、そこから BVE を起動する場合は利用できます。すでに起動している BVE には反映されません。MCP サーバー側だけの設定は、そこから新しく起動した BVE が継承する場合に限り有効です。

## 既定に戻す

```powershell
[Environment]::SetEnvironmentVariable('BVE_DEV_BRIDGE_IMAGE_DIR', $null, 'User')
Remove-Item Env:BVE_DEV_BRIDGE_IMAGE_DIR -ErrorAction SilentlyContinue
```

BVE と起動元を再起動してください。

## 制限

- Windows の固定ローカルドライブの絶対パスを指定します。ドライブのルートではなく、画像専用のサブディレクトリを選択してください。制作データと同じフォルダ、他人が書き込めるフォルダは避けてください。
- DLL は起動時の設定を保持します。UDP/MCP にはディレクトリ変更コマンドがありません。明示的な画像パスも正規化後に設定ディレクトリの直下である場合だけ許可します。
- UNC、ネットワークドライブ、リパースポイントを拒否します。保存時に親ディレクトリを検証し、存在しないディレクトリは必要に応じて作ります。
- 既存ファイルは上書きしません。出力名は ASCII 英数字・アンダースコア・ハイフン、拡張子は jpg/jpeg/png のみです。既定の自動ファイル名は GUID で生成します。
- 設定値が不正なときは画像操作を拒否します。既定値へ自動で切り替えません。
- 設定によって保存先を選ぶことは信頼済み利用者の操作です。同一 PC 上で動く任意のプログラムからの操作を防ぐ認証ではありません。画像取得結果は AI クライアントによって外部サービスへ送られる場合があります。
