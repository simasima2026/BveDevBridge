# ChatGPT で使う

| 使う場所 | このブリッジへの接続 |
|---|---|
| ChatGPT デスクトップの **ローカル Codex** | [Codex の手順](codex.md)と同じ設定。デスクトップの **Settings → MCP servers → Add server → STDIO** からも登録できます。保存後に **Restart** を選びます。 |
| ChatGPT デスクトップの **ローカル Work** | ローカル実行とローカル MCP プラグインに対応する環境では、下記のデスクトップ用プラグインを利用できます。 |
| **Web のカスタム MCP（旧 Developer Mode）／クラウド実行** | 直接接続不可。この接続画面は HTTPS の MCP エンドポイントや対応する Secure MCP Tunnel 用で、ローカルの `python bve_mcp.py` を起動できません。URL に `127.0.0.1:10493` を入れても接続できません。 |

Release の `.mcpb` は Claude デスクトップ用です。ChatGPT や Codex にはインストールしません。Web からローカル実行のスレッドを開ける構成でも、MCP が動く場所は Windows 側で、Web のカスタム MCP がローカル stdio に対応するわけではありません。

画像の保存先を変更する場合は [画像保存先の設定](image-output.md) を参照してください。BVE プロセス側の設定です。

## ローカル Work: 自分の PC で試す

1. [Codex の手順の準備部分](codex.md#1-bve-側と-python-を準備する)どおり、Windows の同じ PC に BVE、BveEX、`BveDevBridge.dll` と Python を用意します。
2. [OpenAI のプラグイン作成手順](https://developers.openai.com/plugins/build/plugins)に沿って、`@plugin-creator` でローカル用プラグインとテスト用のローカルマーケットプレイスを作ります。プラグインの `server/` に同じリリースの `bve_mcp.py` と `bve_cli.py` を置きます。DLL はプラグインに入れません。
3. プラグイン直下の `mcp.json` に次を置きます。`${PLUGIN_ROOT}` はホストが展開するプレースホルダーです。`python` がアプリから見つからない場合は、JSON の `command` に実際の `python.exe` の絶対パスを指定します（Windows の `\` は JSON で `\\` と書きます）。

```json
{
  "mcpServers": {
    "bve_dev_bridge": {
      "type": "stdio",
      "command": "python",
      "args": ["${PLUGIN_ROOT}/server/bve_mcp.py"],
      "cwd": "${PLUGIN_ROOT}",
      "env": {
        "PYTHONIOENCODING": "utf-8"
      }
    }
  }
}
```

Plugin Creator を使わずに用意する場合は、[公式のローカルマーケットプレイス手順](https://developers.openai.com/plugins/build/plugins#install-a-local-plugin-manually)も使えます。たとえばリポジトリ内の `plugins/bve-dev-bridge/` に `mcp.json` と `server/` を置き、同じ階層に `plugin.json`（`{"$schema":"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json","name":"bve-dev-bridge","version":"0.6.4","description":"Local BVE development bridge"}`）を作ります。リポジトリ側の `.agents/plugins/marketplace.json` では、公式例のエントリの `name` を `bve-dev-bridge`、`source.path` を `./plugins/bve-dev-bridge` にします。ここでのリポジトリは手元の作業フォルダで、GitHub への公開は不要です。

保存後にデスクトップアプリを再起動し、**Plugins Directory** で作ったローカルのマーケットプレイスからインストールします。同じ Windows PC で実行する **ローカル Work** を新規に開き、プラグインを選びます。BVE でシナリオを手動で開き、`bve_ping` に `ok: true` と `version` が返ることを確認してください。プラグインが見えない場合は、ローカル実行を選んでいるか、マーケットプレイスを再読込したか、ワークスペースの許可を確認します。

上記は公式仕様に基づく手動構成例です。このガイドでは新規インストールから BVE 実機での応答までを通した確認はできていません。GitHub でのソース公開とは別に、OpenAI の公開 Plugins Directory へのローカル MCP プラグイン提出には承認が必要です。このリポジトリでは OpenAI 用の公開パッケージは配布していません。

## ローカル Work が使えないとき

同じ Windows PC で [ローカル Codex](codex.md) を使うか、通常の PowerShell で CLI を手動実行します。下の例は疎通と状態の確認だけで、ChatGPT のツールとして登録する操作ではありません。結果が必要ならテキストを ChatGPT に貼り付けてください。

```powershell
python 'C:\Users\Public\Documents\BveDevBridge\bve_cli.py' ping
python 'C:\Users\Public\Documents\BveDevBridge\bve_cli.py' status
```

BVE 側の UDP はローカル専用で認証がありません。ポート開放、外部への転送、リモート MCP 化はこの手順では行いません。

## 操作時の注意

- 最初に `bve_claim(owner="route-qa")` で占有し、移動・再読込・ポーズ等には同じ `owner` を渡します。終わったら `bve_release(owner="route-qa")`。`LOCKED` の場合は他の作業が終わるまで待ちます。
- シナリオ読込には 3〜4 分かかることがあります。`bve_wait_ready` は 1 回最大 40 秒で、`NOT_READY_YET` の間は繰り返します。クライアントが先にタイムアウトする場合は `bve_wait_ready(timeout_s=15)` など短い待機を使います。Work 用に変更できるツール呼出しタイムアウト設定は、参照した公式資料では確認できていません。Codex の場合は [`tool_timeout_sec`](codex.md#2-codex-に登録する) を設定できます。
- `LOAD_ERRORS_PENDING` なら `bve_load_errors` などで内容を確認し、`bve_load_dialog(action="continue")` または `bve_load_dialog(action="abort")` を選びます。`auto_continue="known"` は同じシナリオで前回受け入れたエラーと照合し、新しいエラーがない場合のみ自動続行します。
- `TIMEOUT` は実行結果が不明です。操作を繰り返す前に `bve_status` で現在の状態を確認します。

## ライセンスと注意

BveDevBridge は MIT。BVE 本体の利用規約と BveEX の **PolyForm Noncommercial License 1.0.0** は別途適用されます。BveEX の非商用条件の範囲内で使い、BVE・BveEX・SlimDX 等の依存 DLL は同梱・再配布しないでください。詳しくは [README](../README.md#ライセンスと注意) を参照してください。

## 確認した公式資料（2026-12-10）

- [OpenAI: デスクトップ／Web の MCP 接続](https://learn.chatgpt.com/docs/extend/mcp)
- [OpenAI: ChatGPT のカスタム MCP サーバー接続](https://help.openai.com/en/articles/12584461-connecting-custom-mcp-servers-in-chatgpt)
- [OpenAI: プラグインの構成とローカルインストール](https://developers.openai.com/plugins/build/plugins)
- [OpenAI: デスクトップ専用プラグインとローカル MCP](https://developers.openai.com/plugins/deploy/desktop-only)
