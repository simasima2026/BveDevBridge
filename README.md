# BveDevBridge

BVE Trainsim 6 での路線制作を、AI（Claude など）や自作スクリプトから操作するための道具です。BveEX の拡張機能（DLL）と MCP サーバー・CLI からなります。

距離程の移動、自由視点、スクリーンショット、再読込、読込エラーの判定、BVE の起動・終了などができます。AI に「この区間を巡回して確認して」「Map を直したので再読込して前後を比べて」と頼めるようになります。

- シナリオ・車両・Map などのデータは一切変更しません。
- 通信は自分の PC 内（`127.0.0.1:10493/UDP`）だけです。

## 注意：個人の制作支援ツールを片手間で公開したものです。制作データのバックアップは各自で。精度も保証も期待しないでください。

## 必要なもの

| もの | 確認した版 |
|---|---|
| BVE Trainsim | 6.0.7554.619（BVE 5 は未確認） |
| [BveEX](https://github.com/automatic9045/BveEX) | 2.1 |
| Python（MCP サーバー・CLI） | 3.8 以上（標準ライブラリのみ）。mcpb は `python` コマンドで起動するので、コマンドプロンプトで `python --version` が通ること（`py` ランチャーだけでは起動しない） |
| Claude デスクトップアプリ（MCP で使う場合） | — |

Windows 専用です。

通信には UDP の `127.0.0.1:10493` を使います。このポート番号は固定で、変える設定はまだありません。他のアプリが同じポートを使っていると BveDevBridge は通信できません。

> **分からないことがあったら**
> 導入や使い方で迷ったら、作業に使う AI（Claude、ChatGPT、Codex など）にこのリポジトリの URL
> `https://github.com/simasima2026/BveDevBridge`
> を貼り付けて、「これを自分の環境に導入したい」などと聞いてください。README とソースを読んで、あなたの環境に合わせて案内してくれるはずです。

## ライセンスと注意

このリポジトリのコード（BveDevBridge 本体・MCP サーバー・CLI）は **MIT ライセンス**です（`LICENSE`）。

**ただし、動かすのに必要な BVE と BveEX は、それぞれ別の条件で提供されています。** BveDevBridge が MIT でも、これらの条件はなくなりません。使う前に、各配布元の規約を確認してください。

| 依存するもの | 作者 | 条件 | 本リポジトリへの同梱 |
|---|---|---|---|
| BVE Trainsim | mackoy | 本体の利用規約 | なし |
| [BveEX](https://github.com/automatic9045/BveEX)（実行時に必須） | automatic9045 | **PolyForm Noncommercial License 1.0.0（非商用に限る）** | なし |
| BveEx.PluginHost（NuGet。ビルド時の参照のみ） | automatic9045 | NuGet の License Info / BveEX リポジトリを参照 | なし |
| [ObjectiveHarmonyPatch](https://github.com/automatic9045/ObjectiveHarmonyPatch)（NuGet。ビルド時の参照のみ） | automatic9045 | MIT | なし |
| Mackoy.IInputDevice.DLL / SlimDX.dll（BVE 同梱品をビルド時に参照） | mackoy / SlimDX | BVE 同梱物としての条件 | なし |

- 実行には BveEX が要るので、**BveDevBridge を使った作業は BveEX の条件（非商用）の範囲で行ってください**。
- 上の DLL はどれも、このリポジトリにも Releases にも入れていません。再配布もしないでください。
- BVE の非公開の内部を使う機能があります。BVE や BveEX の更新で動かなくなることがあります（下の「実装上の注意」）。
- 個人の制作支援ツールとして作ったものです。動作の保証はしません。

## 導入

- [Codex CLI / IDE 拡張への導入](docs/codex.md)
- [ChatGPT デスクトップ / Work での利用](docs/chatgpt.md)

1. [Releases](../../releases) から `BveDevBridge.dll` と `BveDevBridge-<版>.mcpb` を取得します（自分でビルドする場合は「ビルド」を参照）。
2. BVE を閉じ、`BveDevBridge.dll` を `C:\Users\Public\Documents\BveEx\2.0\Extensions\` に置きます。BveEX は拡張を既定で有効にするので、設定の変更は要りません。
3. Claude デスクトップアプリの「設定 → 拡張機能」に `.mcpb` をドラッグして入れます。
4. BVE でシナリオを開き、Claude に「`bve_ping` を実行して」と頼みます。`version` が返れば成功です。

MCP を使わない場合は、CLI を直接使えます。例: `bve-cli.cmd status`、`bve-cli.cmd goto 151500`。

環境変数で場所を変えられます。

| 環境変数 | 既定 |
|---|---|
| `BVE_EXE` | `C:\Program Files\mackoy\BveTs6\BveTs.exe` |
| `BVEEX_DIR` | `C:\Users\Public\Documents\BveEx` |
| `BVE_DEV_BRIDGE_VIEWS` | `%LOCALAPPDATA%\BveDevBridge\views.json` |

## 使い方の例

- 「長野駅の 80 m 手前、ホームの上 14 m から見下ろした画像を、ストラクチャ名付きで」 → `bve_fcam` + `bve_screenshot(labels=true)`
- 「226,000〜228,000 m を 100 m おきに巡回して一覧画像に」 → `bve_survey`
- 「Map を直したので、ストラクチャは流用して再読込し、前後の差分を」 → `bve_reload(structures=false, compare=true)`
- 「BVE を再起動してこのシナリオを開いて。既知の読込エラーだけなら続行」 → `bve_close` → `bve_open_scenario(auto_continue=known)` → `bve_wait_ready`

複数のチャットや AI で同じ BVE を使うときは、最初に `bve_claim(owner=...)` で占有し、終わったら `bve_release` します。

## 安全性について

- UDP の待ち受けは `127.0.0.1` だけです。外部からは接続できませんが、認証はありません。同じ PC で動く他のプログラムからは操作できます。
- `bve_install_dll` が入れるのは、BveEX フォルダ内の決まった場所に置いた DLL だけです。この場所は BveEX の Extensions と同じく、PC の全ユーザーが書き込めます。

BveDevBridge はシナリオや Map のデータを変更しませんが、BVE の強制終了や DLL の入れ替えなど、実行環境に触れる操作を含みます。制作データ（シナリオ・Map・ストラクチャ等）のバックアップは各自で取ってください。本ツールの使用によって生じた損害について、作者は責任を負いません。

## MCP ツール

| ツール | 内容 |
|---|---|
| `bve_claim` / `bve_release` | 占有（リース）。保持中は他の owner の移動・再読込・ポーズ等を `LOCKED` で拒否。読み取り系は誰でも可 |
| `bve_ping` / `bve_status` | 疎通、距離程・速度・ポーズ・時刻・フレーム番号・視点・リース・メモリ |
| `bve_goto` | 距離程／相対（`delta_m`）／駅名（`station`, `offset_m`）。描画 2 フレームを待って `rendered` |
| `bve_speed` / `bve_pause` | 速度・ポーズ |
| `bve_camera` | 運転台視点からのオフセットとズーム（パネルは残る） |
| `bve_fcam` | 運転台なしの自由視点。距離程・他軌道基準の x/y・向き・ズーム。必要なら列車を視点の後ろへ移動 |
| `bve_screenshot` | Direct3D バックバッファから直接取得。`labels=true` で Put ストラクチャのキー名を画像に書き込む |
| `bve_survey` | 区間を自由視点で巡回し、1 枚の一覧画像（コンタクトシート）で返す（最大 40 地点） |
| `bve_reload` | 再読込（位置・視点を保持）。`structures=false` で Map 等だけ読み直し（ストラクチャ流用、OOM 回避）。読込エラー画面は `auto_continue`（never/known/always、既定 known）で処理 |
| `bve_load_errors` / `bve_load_dialog` / `bve_load_policy` | 読込エラー一覧（前回受け入れた読込との差分つき）、続行／中止、手動読込時の既定方針 |
| `bve_wait_ready` | 読込完了待ち。エラー画面で止まっていれば `LOAD_ERRORS_PENDING` |
| `bve_memory` | 使用メモリ・32bit アドレス残量・危険度と直近の読込履歴 |
| `bve_scenarios` / `bve_open_scenario` | シナリオ一覧（ファイルから直接）と、ウィンドウ操作なしでのシナリオ読込。BVE 未起動なら BveTs.exe をシナリオ引数つきで起動 |
| `bve_stations` / `bve_track` / `bve_structures` | 停車場、曲線・勾配・他軌道、範囲内の Put／Repeater |
| `bve_diff` | 同じ視点の 2 枚を比べた差分画像（変化した画素を赤、全体を黄枠）。`bve_reload(compare=true)` で再読込前後を自動比較 |
| `bve_view_save` / `bve_view_load` / `bve_view_list` / `bve_view_delete` | 名前付き視点（`%LOCALAPPDATA%\BveDevBridge\views.json`、全チャット共通） |
| `bve_time` / `bve_light` | ゲーム内時刻の変更、地図の光（環境光・平行光）を一時的に夜・夕方などへ |
| `bve_draw_range` | ストラクチャの描画ブロックを一時的に前後へ広げる（遠方クリップは BVE の描画距離のまま） |
| `bve_signals` | 閉そく・信号現示・制限速度、先行列車、ATS/ATC パネル値 |
| `bve_close` | BVE を閉じる（ウィンドウを閉じるのと同じ）。他の owner が占有中なら `LOCKED`。閉じないとき `force=true` で強制終了 |
| `bve_install_dll` | BVE を閉じた状態で、用意した DLL（`<BveEX フォルダ>\BveDevBridgeCli\pending_<版>\BveDevBridge.dll`）を Extensions に入れる。入れ替え前の DLL は自動でバックアップ |
| `bve_perf` / `bve_perf_survey` | フレームレート（平均・p95・最大フレーム時間）、区間ごとに測って遅い場所を列挙 |

エラーは英語の固定コード: `TIMEOUT`, `CONNECTION`, `NO_SCENARIO`, `LOCKED`, `OUT_OF_RANGE`, `NOT_FOUND`, `AMBIGUOUS`, `BAD_REQUEST`, `BUSY`, `CAPTURE_FAILED`, `LOAD_ERRORS_PENDING`, `RESPONSE_TOO_LARGE`, `INTERNAL`。
`TIMEOUT` は実行されたか不明。再試行の前に `bve_status`。


## ビルド

```
dotnet build src/BveDevBridge/BveDevBridge.csproj -c Release -p:BveDir="C:\Program Files\mackoy\BveTs6"
```

- .NET SDK 8 以上が必要です。.NET Framework Developer Pack は要りません（参照アセンブリを NuGet から取得します）。
- `Mackoy.IInputDevice.DLL` と `SlimDX.dll` は BVE 本体のものを参照するだけです。
- 出力は `src/BveDevBridge/bin/Release/net48/BveDevBridge.dll` です。

MCP 拡張（.mcpb）の作り方:

```
mkdir mcpb\server
copy bve_mcp.py mcpb\server\
copy bve_cli.py mcpb\server\
npx @anthropic-ai/mcpb pack mcpb BveDevBridge.mcpb
```

テスト（模擬 BVE を相手にした MCP・CLI のテスト）: `python -m unittest discover -s tests`

## 実装上の注意

- 視点の変更は `ObjectDrawer.Draw` の前後だけ適用して戻す（BVE は毎フレーム視点を再計算するため）。パネル・補助表示は `VehiclePanel.Draw` / `AssistantSet.Draw` を自由視点中だけ省略。
- ストラクチャは列車の周囲のブロックにしか作られない。自由視点が範囲外なら列車を移動する（`train_moved`）。後ろ向きは描画距離が短い。
- 読込エラー画面はモーダル表示中も WinForms タイマーが回るため、拡張から一覧を読み `DialogResult` で閉じられる。
- `known` 方針の比較は「本文＋ファイル名」（行番号は見ない）。同じシナリオの前回受け入れた読込が基準。
- ラベルはスクリーンショット画像にだけ描く。BVE の画面や Map には何も足さない。
- `UdpTransport.cs` と `BridgeDiagnostics.cs` は、ソースを失った自作の 0.3.1 を DLL から復元したもの（再ビルドして元と同等であることを確認済み）。
- 照明（MapLight）と読込エラー画面は、BveEX が公開していない BVE 内部をリフレクションで探して使っている。BVE や BveEX の版が変わると、これらの機能だけ動かなくなる可能性がある。


## 変更履歴

`CHANGELOG.md` を参照してください。
