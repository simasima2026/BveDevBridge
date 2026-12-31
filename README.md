# BveDevBridge

BVE Trainsim 6 での路線制作を、AI（Claude など）や自作スクリプトから操作するためのツールです。BveEX の拡張機能（DLL）と MCP サーバー・CLI からなります。

距離程の移動、自由視点、スクリーンショット、再読込、読込エラーの判定、BVE の起動・終了などができます。AI に「この区間を巡回して確認して」「Map を直したので再読込して前後を比べて」と頼めるようになります。

- 通常のシミュレータ操作ではシナリオ・車両・Map を編集しません。画像・設定の保存や実行環境の変更を伴う機能があります。
- DLL と MCP サーバー・CLI 間の UDP はループバック限定です。AI クライアントが取得情報を外部サービスへ送信する場合があります。

## 注意：個人の制作支援ツールを片手間で公開したものです。制作データのバックアップは各自で。精度も保証も期待しないでください。

## 必要なもの

| もの | 確認した版 |
|---|---|
| BVE Trainsim | 6.0.7554.619（BVE 5 は未確認） |
| [BveEX](https://github.com/automatic9045/BveEX) | 2.1 |
| Python（MCP サーバー・CLI） | 3.8 以上（標準ライブラリのみ）。mcpb は `python` コマンドで起動するので、コマンドプロンプトで `python --version` が通ること（`py` ランチャーだけでは起動しない） |
| 対応 MCP クライアント（任意。CLI 単独でも利用可） | Claude デスクトップ、ローカル Codex など |

Windows 専用です。

通信には UDP の `127.0.0.1:10493` を使います。このポート番号は固定で、変える設定はまだありません。他のアプリが同じポートを使っていると BveDevBridge は通信できません。CLI の明示的な `--legacy` モードのみ、別の BveSpeedInterface 向けに `127.0.0.1:10492/UDP` を使います。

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
| [Harmony](https://github.com/pardeike/Harmony)（NuGet `Lib.Harmony`。ビルド時の参照のみ。実行時は BveEX 同梱品を使う） | Andreas Pardeike | MIT | なし |
| Mackoy.IInputDevice.DLL（BVE 同梱品をビルド時に参照） | mackoy | BVE 同梱物としての条件 | なし |
| SlimDX.dll（BVE 同梱品をビルド時に参照） | SlimDX | MIT（BVE 同梱版を参照） | なし |

- 実行には BveEX が要るので、**BveDevBridge を使った作業は BveEX の条件（非商用）の範囲で行ってください**。
- 上の DLL はどれも、このリポジトリにも Releases にも入れていません。再配布もしないでください。
- BVE の非公開の内部を使う機能があります。BVE や BveEX の更新で動かなくなることがあります（下の「実装上の注意」）。
- 個人の制作支援ツールとして作ったものです。動作の保証はしません。

## 導入

- [Codex CLI / IDE 拡張への導入](docs/codex.md)
- [ChatGPT デスクトップ / Work での利用](docs/chatgpt.md)

1. [Releases](../../releases) からライセンス付き DLL ZIP と `BveDevBridge-<版>.mcpb` を取得し、ZIP を展開します（旧版 v0.6.3 は DLL 単体配布）（自分でビルドする場合は「ビルド」を参照）。
2. BVE を閉じ、`BveDevBridge.dll` を `C:\Users\Public\Documents\BveEx\2.0\Extensions\` に置きます。BveEX は拡張を既定で有効にするので、設定の変更は要りません。
3. Claude デスクトップアプリの「設定 → 拡張機能」に `.mcpb` をドラッグして入れます。以前の版が入っているときは、先にその画面で削除してください。0.6.3 以前の版が残っていると、新しい版を入れても古いほうが動き続けることがありました。
4. BVE でシナリオを開き、Claude に「`bve_ping` を実行して」と頼みます。`version` が返れば成功です。

MCP を使わない場合は、CLI を直接使えます。例: `bve-cli.cmd status`、`bve-cli.cmd goto 151500`。

環境変数で場所を変えられます。画像と測定結果の出力先は BVE プロセス側、それ以外は MCP サーバー側の設定です。

| 環境変数 | 既定 |
|---|---|
| `BVE_EXE` | `C:\Program Files\mackoy\BveTs6\BveTs.exe` |
| `BVEEX_DIR` | `C:\Users\Public\Documents\BveEx` |
| `BVE_DEV_BRIDGE_VIEWS` | `%LOCALAPPDATA%\BveDevBridge\views.json` |
| `BVE_DEV_BRIDGE_IMAGE_DIR` | `%LOCALAPPDATA%\BveDevBridge\images`（DLL 0.6.2 以降） |
| `BVE_DEV_BRIDGE_PROFILE_DIR` | `%LOCALAPPDATA%\BveDevBridge\profiles`（DLL 0.7.0 以降） |

### 画像の保存場所を変更する（任意）

BVE を閉じ、Windows PowerShell でユーザー環境変数を設定します。例：

```powershell
[Environment]::SetEnvironmentVariable('BVE_DEV_BRIDGE_IMAGE_DIR', 'D:\BveQA\images', 'User')
```

BVE と、BVE を自動起動する AI クライアントを再起動してください。既存の PowerShell セッションから起動する場合は同じ値を `$env:BVE_DEV_BRIDGE_IMAGE_DIR` にも設定してください。既定値に戻すには次を実行して再起動します。

```powershell
[Environment]::SetEnvironmentVariable('BVE_DEV_BRIDGE_IMAGE_DIR', $null, 'User')
Remove-Item Env:BVE_DEV_BRIDGE_IMAGE_DIR -ErrorAction SilentlyContinue
```

ローカル固定ドライブの専用ディレクトリを絶対パスで指定してください。ドライブ直下、UNC、ネットワークドライブ、リパースポイントを含むパスは不可です。既存ファイルの上書きや他ディレクトリへの保存はできません。不正な設定は画像操作時に拒否され、既定値へは自動で戻りません。UDP/MCP から保存先ディレクトリ設定を変更できません。詳細は [画像保存先の設定](docs/image-output.md) を参照してください.

## 使い方の例

- 「長野駅の 80 m 手前、ホームの上 14 m から見下ろした画像を、ストラクチャ名付きで」 → `bve_fcam` + `bve_screenshot(labels=true)`
- 「226,000〜228,000 m を 100 m おきに巡回して一覧画像に」 → `bve_survey`
- 「Map を直したので、ストラクチャは流用して再読込し、前後の差分を」 → `bve_reload(structures=false, compare=true)`
- 「BVE を再起動してこのシナリオを開いて。既知の読込エラーだけなら続行」 → `bve_close` → `bve_open_scenario(auto_continue=known)` → `bve_wait_ready`

複数のチャットや AI で同じ BVE を使うときは、最初に `bve_claim(owner=...)` で占有し、終わったら `bve_release` します。

- 「この場所が重い。何が原因か測って」 → `bve_pause` → `bve_render_profile`（詳しくは [性能とメモリの測定](docs/profiling.md)）

## 安全性について

本ツールは、信頼できる利用者およびプログラムのみが動作する個人用 Windows PC での制作支援を想定した非公式ツールです。BVE Trainsim・BveEX の公式機能ではありません。

- DLL と MCP サーバー・CLI 間の UDP は 127.0.0.1:10493（legacy は 10492）に限定されます。認証はなく、同一 PC の他のプログラムから操作できます。外部へのポート転送は行わないでください。
- MCP クライアントによっては、画像、絶対パス、作者名、ストラクチャ名、読込エラーなどが外部 AI サービスへ送信されます。未公開データや第三者の制作物の取り扱いに注意してください。シナリオの参照先等によっては OS がネットワーク共有へアクセスすることもあります。
- リースは操作競合の防止用であり、認証・アクセス制御ではありません。
- 通常の操作では制作データを編集しませんが、画像・設定の保存、BVE の起動・終了、DLL の入れ替えなどが可能です。
- 画像出力は BVE 起動時の利用者設定 `BVE_DEV_BRIDGE_IMAGE_DIR`（未設定時は `%LOCALAPPDATA%\BveDevBridge\images`）の直下に限定されます。既存ファイルは上書きせず、UNC・ネットワークドライブ・リパースポイントを拒否します。CLI の `screenshot --path` もその場所に限ります。画像は自動削除されないため、不要な画像は手動で削除してください。
- 測定結果は `%LOCALAPPDATA%\BveDevBridge\profiles`（BVE 起動時の `BVE_DEV_BRIDGE_PROFILE_DIR` で変更可）に保存されます。モデルの絶対パスを含み、自動では削除されません。
- bve_install_dll は既定で無効です。信頼済み DLL を自分でステージし、MCP サーバーの環境変数 BVE_DEV_BRIDGE_ENABLE_DLL_INSTALL=1 を設定して再起動した場合のみ使用できます。コピー時のハッシュ照合は配布元の真正性を証明しません。共有書き込み可能なフォルダに注意してください。
- BVE の終了には OS 側の PID・実行ファイルの確認が必要です。応答がない場合やプロセス状態が不明な場合は手動で終了してください。BVE_EXE を実際の実行ファイルと一致させてください。
- BVE や AI クライアントを管理者権限で実行しないでください。強制終了、DLL 入れ替え、未知の読込エラーの続行には利用者の明示的な承認が必要です。MCP の注釈や指示はクライアントによる承認を保証しません。

制作データは事前にバックアップしてください。本ツールは MIT ライセンスに基づき無保証で提供されます。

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
| `bve_memory` | 使用メモリ・32bit アドレス残量・危険度と直近の読込履歴（64bit の危険度は unknown。OOM を予測するものではない） |
| `bve_scenarios` / `bve_open_scenario` | シナリオ一覧（ファイルから直接）と、ウィンドウ操作なしでのシナリオ読込。BVE 未起動なら BveTs.exe をシナリオ引数つきで起動 |
| `bve_stations` / `bve_track` / `bve_structures` | 停車場、曲線・勾配・他軌道、範囲内の Put／Repeater |
| `bve_diff` | 同じ視点の 2 枚を比べた差分画像（変化した画素を赤、全体を黄枠）。`bve_reload(compare=true)` で再読込前後を自動比較 |
| `bve_view_save` / `bve_view_load` / `bve_view_list` / `bve_view_delete` | 名前付き視点（`%LOCALAPPDATA%\BveDevBridge\views.json`、全チャット共通） |
| `bve_time` / `bve_light` | ゲーム内時刻の変更、地図の光（環境光・平行光）を一時的に夜・夕方などへ |
| `bve_draw_range` | ストラクチャの描画ブロックを一時的に前後へ広げる（遠方クリップは BVE の描画距離のまま） |
| `bve_signals` | 閉そく・信号現示・制限速度、先行列車、ATS/ATC パネル値 |
| `bve_close` | BVE を閉じる（ウィンドウを閉じるのと同じ）。他の owner が占有中なら `LOCKED`。閉じないとき `force=true` で強制終了 |
| `bve_install_dll` | 既定無効（明示的な opt-in が必要）。BVE を閉じた状態で、用意した DLL（`<BveEX フォルダ>\BveDevBridgeCli\pending_<版>\BveDevBridge.dll`）を Extensions に入れる。入れ替え前の DLL は自動でバックアップ |
| `bve_perf` / `bve_perf_survey` | フレームレート（平均・中央値・p95・p99・最大フレーム時間）、区間ごとに測って遅い場所を列挙。`detail` で描画呼び出し数・CPU 時間・メモリも並べる |
| `bve_render_profile` | その場の描画負荷を一括測定。CPU 側の内訳、実際の Direct3D 描画呼び出し数、重いモデルと 25 m ブロックの順位（DLL 0.7.0 以降） |
| `bve_profile_start` / `bve_profile_stop` / `bve_profile_report` | 走行中など長めの測定の開始・終了と、結果の並べ替え（DLL 0.7.0 以降） |
| `bve_resource_stats` | 読み込み済みのモデル・メッシュ・テクスチャ・25 m ブロックの台帳と順位（DLL 0.7.0 以降） |
| `bve_memory_snapshot` / `bve_memory_diff` | プロセス・.NET・Direct3D のメモリの記録と差分（DLL 0.7.0 以降） |
| `bve_auto_run` | 自動で走らせ、停止位置・時刻・信号での停止・FPS・エラーを距離程つきで記録。記録だけ、ノッチの再生もできる（DLL 0.8.0 以降、試作。[説明](docs/auto-run.md)） |
| `bve_model_trial` | 直した .x を、シナリオを読み直さずに画面で確かめる（DLL 0.8.0 以降、試作。[説明](docs/model-trial.md)） |

主なエラーコード（非網羅）: `PROCESS_UNKNOWN`, `DISABLED`, `TIMEOUT`, `CONNECTION`, `NO_SCENARIO`, `LOCKED`, `OUT_OF_RANGE`, `NOT_FOUND`, `AMBIGUOUS`, `BAD_REQUEST`, `BUSY`, `CAPTURE_FAILED`, `LOAD_ERRORS_PENDING`, `RESPONSE_TOO_LARGE`, `INTERNAL`。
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
copy LICENSE mcpb\LICENSE
npx @anthropic-ai/mcpb pack mcpb BveDevBridge.mcpb
```

Release には DLL 単体ではなく `BveDevBridge.dll` と `LICENSE` のみを含む ZIP を添付します。新規配布前に ZIP と MCPB の内容、ライセンス、DLL のビルドパス、SHA-256 を確認してください。依存 DLL や PDB は含めません。詳細は [リリース手順](docs/release.md) を参照してください。

テスト（模擬 BVE を相手にした MCP・CLI のテスト）: `python -m unittest discover -s tests`

BVE を使わない DLL 側のテスト: `dotnet run --project tests/ProfilerSmoke`、自動走行を模擬の列車で試すテスト: `dotnet run --project tests/AutoRunSmoke`

## 実際の使用例

制作中の長野新幹線データにおける、Claudeを用いた北長野駅周辺の景観制作・検証の例です。

AIがBveDevBridgeを介して自由視点の移動とスクリーンショットの取得を繰り返し、車両の配置・向き・架線設備などを確認しています。実際の描画結果を基に、問題箇所の特定、Mapデータの修正、再読込による確認といった一連の作業を進めることができます。

Claudeによる景観の確認と修正作業
<img width="812" height="931" alt="image" src="https://github.com/user-attachments/assets/a1774060-a1f5-4ef9-88b6-844942579d11" />

BveDevBridgeを介して取得した北長野駅構内の画像
<img width="1280" height="652" alt="image" src="https://github.com/user-attachments/assets/c3a27dba-10d9-4dd5-8d5d-6f30104b685a" /><img width="1280" height="652" alt="image" src="https://github.com/user-attachments/assets/e4451c5b-56d4-46ad-a886-caac3d72d581" />



※ 掲載画像はデモ用に作成したものではなく、実際の路線制作作業中のものです。データの編集自体はAIクライアント側で行っており、BveDevBridgeはBVE本体の操作と実機検証を担っています。

## 実装上の注意(というか走り書きメモ)

- 視点の変更は `ObjectDrawer.Draw` の前後だけ適用して戻す（BVE は毎フレーム視点を再計算するため）。パネル・補助表示は `VehiclePanel.Draw` / `AssistantSet.Draw` を自由視点中だけ省略。
- ストラクチャは列車の周囲のブロックにしか作られない。自由視点が範囲外なら列車を移動する（`train_moved`）。後ろ向きは描画距離が短い。
- 読込エラー画面はモーダル表示中も WinForms タイマーが回るため、拡張から一覧を読み `DialogResult` で閉じられる。
- `known` 方針の比較は「本文＋ファイル名」（行番号は見ない）。同じシナリオの前回受け入れた読込が基準。
- ラベルはスクリーンショット画像にだけ描く。BVE の画面や Map には何も足さない。
- `UdpTransport.cs` と `BridgeDiagnostics.cs` は、ソースを失った自作の 0.3.1 を DLL から復元したもの（再ビルドして元と同等であることを確認済み）。
- 照明（MapLight）と読込エラー画面は、BveEX が公開していない BVE 内部をリフレクションで探して使っている。BVE や BveEX の版が変わると、これらの機能だけ動かなくなる可能性がある。


## 変更履歴

`CHANGELOG.md` を参照してください。
