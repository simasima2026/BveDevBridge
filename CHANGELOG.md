# 変更履歴

## 0.7.0（DLL・MCP）

- 描画負荷の測定を追加（`bve_render_profile`、`bve_profile_start` / `stop` / `report`）。フレーム時間、描画の段階ごとの CPU 側の時間、実際の Direct3D 描画呼び出し数、三角形、テクスチャと材質の切り替え、GC、モデル別と 25 m ブロック別の順位。フックは測定中だけ置く。
- 読み込み済みリソースの台帳（`bve_resource_stats`）と、メモリの記録・差分（`bve_memory_snapshot` / `bve_memory_diff`）を追加。
- `bve_perf` に中央値・p99・描画の時間（全体とストラクチャ）・画面スレッドの CPU 使用率・gen2 GC を、`bve_perf_survey` に `detail` を追加。`bve_memory` の読込履歴に .x の読込数と時間を追加。
- `bve_fcam` に存在しない軌道名を渡すと、エラーを返しながら視点だけ動いていた不具合を修正。失敗したときは元の視点のままにする。
- `system_counters` で、CPU が実際に動いていた速さ（`cpu_clock`）も読めるようにした。
- メモリの記録に、閉じたあともメモリに残っているシナリオ（`closed_scenarios_still_in_memory`）を追加。`objects=true` で、何がそれを参照しているかと、.NET の型ごとの容量も調べる。
- 測定結果の `files` に、エクスプローラーから見える実際の保存場所を返す（ストアアプリ形式の Claude デスクトップから起動した BVE では、書き込み先が振り替えられるため）。
- 既存のコマンド名・引数・返り値の項目は変えていない。0.6.2 の DLL でも従来のツールは動く。
- 詳細は [性能とメモリの測定](docs/profiling.md)。

## 0.6.4（公開前安全対策、DLL 0.6.2）

- 画像出力を専用ディレクトリに制限し、上書き・リパースポイントを拒否。画像と巡回地点数に上限を追加。利用者は BVE 起動時の環境変数 `BVE_DEV_BRIDGE_IMAGE_DIR` で保存先を変更可能。
- DLL 更新の既定無効化、BVE プロセス識別・三状態管理、MCP 注釈と承認指示。
- 64bit メモリ危険度を unknown とし、配布ライセンスとプライバシー説明を改善。
- Windows 実機・DLL ビルドの確認後にリリースすること。

## 0.6.3（MCP のみ）
- 起動直後の読込エラー判定を `bve_wait_ready` 側でも行うようにした。BVE の起動から読込までは 3〜4 分かかり、ダイアログは `bve_open_scenario` が返った後に出るため
- BVE をジョブから切り離して起動する。MCP サーバーが再起動・更新されても BVE が道連れで終了しないように
- 実機確認：`bve_close`（通常終了）、`bve_install_dll`（「インストール済み」の判定）、再読込時の `known` 自動続行は合格

## 0.6.2（MCP のみ。DLL は 0.6.1 のまま）
- `bve_close`：BVE を閉じる（ウィンドウを閉じるのと同じ）。他の owner が占有中なら LOCKED。閉じないとき `force=true` で強制終了
- `bve_install_dll(version)`：BVE を閉じた状態で `<BveEX フォルダ>\BveDevBridgeCli\pending_<version>\BveDevBridge.dll` を Extensions に入れる。入れ替える前の DLL は `backup_before_<version>_<日時>` に保存する
- 読込エラーの基準をこの PC に保存（`%LOCALAPPDATA%\BveDevBridge\load_baselines.json`）。BVE を起動し直した直後でも、既知のエラーだけなら `bve_open_scenario(auto_continue=known)` で自動続行する

## 0.6.1（2026-12-10 実機確認後の修正）
- 読込エラーの基準登録を修正：BveEX の ScenarioCreated はエラーダイアログより**前**に来るため、そこで基準登録せず、続行（自動・コマンド・手動）またはダイアログなしで読み込み完了した時点で登録。中止・シナリオ終了なら登録しない
- 同じ原因で `bve_reload(auto_continue=known)` の方針が消えて `never` 扱いになっていた不具合を修正
- 待ち時間の上限を 40 秒に（リモート MCP 呼び出しは約 60 秒で切れるため）。既定は 35 秒
- `bve_reload(compare=true)` が読込中に返った場合、次の `bve_wait_ready` で差分画像を返す
- `bve_diff` は縦横比が同じなら解像度の違う画像を自動で縮小して比較
- `bve_fcam` で列車を動かしたとき、`camera_from_train_m` を移動後の位置で返す
- `bve_track` の他軌道を近い順に `max_tracks`（既定 40）件まで。自軌道と完全に重なる軌道は `on_own_track_keys` にキーだけ列挙

## 0.6.0 以前
- 0.6.0 差分画像、視点の保存、時刻・光の一時変更、信号・閉そく、FPS 測定、描画範囲の一時拡大
- 0.5.1 シナリオ一覧とスクリプトからのシナリオ読込（起動も）
- 0.5.0 読込エラーの取得と自動続行、メモリ表示、占有（リース）、巡回一覧画像、ストラクチャ名ラベル
- 0.4.0 自由視点 `fcam`、ズーム、Map のみ再読込、再読込で視点保持
- 0.3.1（別セッション）UDP 受信の専用スレッド化、診断ログ、再読込を `LoadScenario` に変更
- 0.3 MCP 化、スクリーンショット、描画完了検知、再読込、カメラ、駅・相対移動、軌道・ストラクチャ情報、エラーコード
- 0.2 ポーズ中も応答（UI タイマー）、`pause`
- 0.1 距離程移動（UDP、Tick 処理）
