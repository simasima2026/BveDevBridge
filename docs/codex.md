# Codex CLI / IDE 拡張で使う

BVE と同じ Windows PC 上で Codex のローカルセッションを使います。Claude 用の `.mcpb` は不要です。構成は **Codex → Python（stdio）→ BveDevBridge.dll（`127.0.0.1:10493/UDP`）→ BVE** です。クラウド側の `127.0.0.1` は Windows PC を指しません。

画像の保存先は任意で設定できます。[画像保存先の設定](image-output.md) を参照してください。BVE プロセスに環境変数を継承させる必要があります。

## 1. BVE 側と Python を準備する

1. BVE 6、BveEX、Python 3.8 以上を Windows に入れます。プロジェクトで確認済みの組み合わせは BVE 6.0.7554.619、BveEX 2.1、Python 3.11 です。Python の追加パッケージは不要です。
2. BVE を閉じ、[Releases](https://github.com/simasima2026/BveDevBridge/releases) の DLL ZIP を展開し、`BveDevBridge.dll` を `C:\Users\Public\Documents\BveEx\2.0\Extensions\` に置きます。BveEX の置き場所を変えている場合は実際の拡張フォルダを使います。MCP と DLL の版番号は一致しない場合があります（例: MCP 0.6.4 に対して DLL 0.6.2）。
3. 同じリリースの **Source code (zip)** を展開し、`bve_mcp.py` と `bve_cli.py` を同じフォルダに置きます。前者が後者を import します。以下は `C:\Users\Public\Documents\BveDevBridge\` の例です。スクリプトを普段置く場所としては、信頼できる利用者だけが書き込めるフォルダを選んでください。

## 2. Codex に登録する

ユーザー設定 `%USERPROFILE%\.codex\config.toml`（`CODEX_HOME` を変更した場合はその配下）、または信頼済みプロジェクトの `.codex/config.toml` に次を追加します。CLI と IDE 拡張で設定を共有できます。

```toml
[mcp_servers.bve_dev_bridge]
command = "python"
args = ['C:\Users\Public\Documents\BveDevBridge\bve_mcp.py']
tool_timeout_sec = 90

[mcp_servers.bve_dev_bridge.env]
PYTHONIOENCODING = "utf-8"
# 以下は既定の場所と違う場合のみ。必要な行の # を外して書き換える。
# BVE_EXE = 'C:\Program Files\mackoy\BveTs6\BveTs.exe'
# BVEEX_DIR = 'C:\Users\Public\Documents\BveEx'
# BVE_DEV_BRIDGE_VIEWS = 'C:\Users\Public\Documents\BveDevBridge\views.json'
```

`python --version` で実際の Python が起動することを確認します。Codex から見つからない場合は、`command` に実際の `python.exe` の絶対パスを指定します。パスのシングルクォートは TOML のリテラル文字列です。`%USERPROFILE%` などの表記を設定値に貼り付けず、実際のパスを指定してください。`PYTHONIOENCODING = "utf-8"` は日本語の入出力を含めて必須です。

CLI だけで登録するなら、上の表を手で追加する代わりに PowerShell で次を実行し、生成された設定に `tool_timeout_sec = 90` を追記できます。

```powershell
codex mcp add bve_dev_bridge --env PYTHONIOENCODING=utf-8 -- python 'C:\Users\Public\Documents\BveDevBridge\bve_mcp.py'
```

IDE では歯車 → **MCP servers** → **Add server** の STDIO でも登録できます。環境変数とタイムアウトを確実に指定したい場合は上の TOML を使います。設定後は CLI を開き直すか、IDE 拡張を再起動してください。

## 3. 疎通と権限を切り分ける

1. Windows で BVE を起動し、シナリオを手動で開きます。初回は BVE の自動起動を試すより、この方法で DLL と UDP の疎通を先に確認できます。
2. `codex mcp list`（TUI では `/mcp`）でサーバーを確認し、「`bve_ping` を呼び、`version` を表示して」と指示します。`ok: true` と `version` が返れば BVE 側まで到達しています。`version` は MCP パッケージの版番号ではなく、DLL の応答です。
3. MCP 自体が見えない場合は、設定場所、パス、Python、プロジェクトの信頼設定、クライアントの再起動を確認します。MCP が見えても `bve_ping` が応答しないときは、同じ PC の通常の PowerShell で次を試し、BVE の起動状態、拡張の読込、ローカル実行先を切り分けます。

```powershell
python 'C:\Users\Public\Documents\BveDevBridge\bve_cli.py' ping
```

- 上の MCP 登録では Python が Windows のローカル MCP ホストで動きます。Codex のシェルで `bve_cli.py` を起動する場合は別経路で、そのコマンドと子プロセスに Windows サンドボックスの制限が適用されます。シェル側だけ失敗するなら、まず登録済み MCP か通常の PowerShell を使ってください。
- 承認可能な環境では、必要な CLI コマンドだけ承認して実行する方法があります。CLI を継続してサンドボックス内で使う場合、従来の `workspace-write` 設定には `[sandbox_workspace_write]` の `network_access = true` があります。これは外向き通信全般を許可する設定で、UDP ポートだけの例外でも MCP の設定でもありません。管理ポリシーが優先されます。Windows の MXC では、管理ネットワーク使用時の有効な `allow_local_binding` など、実際に適用されるプロファイルを公式の Windows ガイドで確認してください。全権限化や UDP の外部公開は不要です。
- `bve_open_scenario` は BVE が起動していなければ `BVE_EXE` を起動できます。実際の `BveTs.exe` のパス、シナリオへのアクセス、BVE のウィンドウを表示できる Windows セッションが必要です。起動が拒否される、またはプロセスが維持されない場合は手動起動して `bve_ping` から再確認します。`launch=false` で新規起動を禁止できます。各 Windows ポリシー下での UDP 疎通と BVE 自動起動は、この導入手順としては未確認です。

## 操作時の注意

- 移動・再読込・ポーズ等の前に `bve_claim(owner="route-qa")` で占有し、操作には同じ `owner` を渡します。終了時は `bve_release(owner="route-qa")`。`LOCKED` なら他の作業が終わるのを待ちます。BVE が未起動で占有できないときは、BVE の起動・読込後に占有してから操作します。
- シナリオの読込に 3〜4 分かかることがあります。`bve_wait_ready(timeout_s=35)` は 1 回最大 40 秒です。`NOT_READY_YET` の間は待機を繰り返し、`ready: true` まで待ちます。Codex 側の `tool_timeout_sec` は、通常の 40 秒待機に余裕を持たせて上では 90 秒にしています。クライアント側で先に切れるときはこの値を見直します。サーバーの 40 秒上限は変わりません。
- `LOAD_ERRORS_PENDING` なら、返された一覧または `bve_load_errors` で内容を確認し、`bve_load_dialog(action="continue")` または `bve_load_dialog(action="abort")` を選びます。`auto_continue="known"` は同じシナリオで前回受け入れたエラーと照合し、新しいエラーがない場合だけ自動続行します。初回や新しいエラーは確認が必要です。
- `TIMEOUT` は操作が実行されたか不明という意味です。直前の操作を再試行する前に `bve_status` で状態を確認します。

## ライセンスと注意

BveDevBridge は MIT ですが、BVE 本体には配布元の利用規約があり、実行に必要な BveEX は **PolyForm Noncommercial License 1.0.0** です。利用は BveEX の非商用条件の範囲内で行い、BVE・BveEX・SlimDX 等の依存 DLL は同梱・再配布せず、各配布元から用意してください。詳しくは [README](../README.md#ライセンスと注意) を参照してください。

## 確認した公式資料（2026-12-10）

- [OpenAI: MCP（CLI、IDE、config.toml）](https://learn.chatgpt.com/docs/extend/mcp?surface=cli)
- [OpenAI: config.toml 設定リファレンス](https://learn.chatgpt.com/docs/config-file/config-reference)
- [OpenAI: Windows サンドボックス](https://learn.chatgpt.com/docs/windows/windows-sandbox)
