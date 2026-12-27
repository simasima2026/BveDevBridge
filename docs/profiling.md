# 性能とメモリの測定（DLL 0.7.0 以降）

BVE が遅い、メモリが増え続ける、といったときに原因を数字で調べるための機能です。BVE の実行ファイルや DLL は書き換えません。詳しい測定に使うフックは測定中だけ BVE のメモリ上に置き、終わると外します。

## まず何を使うか

| 知りたいこと | ツール |
|---|---|
| いまの FPS とフレーム時間、描画の時間と CPU の使用率 | `bve_perf`（常時測っているので軽い） |
| どの場所が遅いか | `bve_perf_survey`。`detail=frame` で描画呼び出し数やメモリも並ぶ |
| なぜ遅いか、どのストラクチャが重いか | `bve_render_profile` |
| 走行中や、たまに起きる引っかかり | `bve_profile_start` → 走る → `bve_profile_stop` |
| 別の順位で見直す | `bve_profile_report(section=models, sort=triangles_per_frame)` など |
| 読み込んでいるモデル・テクスチャの量 | `bve_resource_stats` |
| 再読込の前後でメモリがどう変わったか | `bve_memory_snapshot` を 2 回 → `bve_memory_diff(from, to)` |

比べるときは、ポーズして同じ位置・同じ視点で測ってください。CLI では `profile`、`resources`、`memory-snapshot`、`memory-diff`、`system-counters` が対応します。

## 測定の細かさ

| detail | 測るもの | 負荷 |
|---|---|---|
| `frame` | フレームごとの時間、Direct3D の呼び出し数、GC | 小さい |
| `block` | 上に加えて 25 m ブロックごと | 中くらい |
| `model` | 上に加えてモデルごと（`Model.Draw` のたびに計測） | 大きい |

`bve_render_profile(compare_overhead=true)` は、測定なし、測定あり、測定なしの順に測り、測定そのものでフレーム時間がどれだけ延びたかを `overhead` に返します。前後の「測定なし」の差より十分に大きいときだけ意味があります。

実機での例（BVE 6.0.7554.619、停止中、`model`、1 フレームに `Model.Draw` 28,698 回・描画呼び出し 50,519 回）では、測定なしが 32.84 ms と 33.09 ms、測定ありが 32.95 ms で、差は見えませんでした。PC やシナリオによって変わるので、気になるときは自分の環境で測ってください。

## 数値の意味

- `*_ms` はすべて CPU 側で経過した時間です。GPU の処理時間ではありません。GPU の時間は測っていません。
- `cpu_side_ms` の項目は入れ子です。`render` ⊃ `main_draw` ⊃ `scene` ⊃ `objects` ⊃ `structures`。足し合わせないでください。`trains` は他列車です。
- `render_outside_main_draw` には画面への表示（Present）が入ります。GPU が追いつかないとき、BVE はここで待ちます。`main_draw` が大半なら CPU 側、`render_outside_main_draw` が大半なら GPU 側（または垂直同期）を疑います。
- `outside_render` は描画以外の時間です。シミュレーションの更新、BveEX プラグイン、次のフレームまでの待ちが混ざっていて、更新だけを分けては測れません。`bveex_plugins` は BveEX プラグインの Tick の時間です。
- `bve_perf` の `display` には、BVE が最前面か、垂直同期の設定、描画の大きさが出ます。FPS を比べるときは、この条件もそろえてください。
- `model_draws` は BVE の `Model.Draw` の回数、`direct3d_draw_calls` は Direct3D 9 に届いた描画呼び出しの数です。材質が複数あるモデルは 1 回の `Model.Draw` で何度も描画を呼びます。不透明と半透明の 2 回に分けて呼ばれるので、何も描かない `Model.Draw` もあります（`model_draws_without_direct3d_draw`）。
- `vertices_in_indexed_draws` は、索引つきの描画呼び出しに渡された頂点数の合計です。
- `texture_changes_stage0` は、直前と違うテクスチャが指定された回数です。`set_texture` は指定された回数そのものです。
- `cpu_use` は、BVE の画面スレッドが CPU を使っていた割合（`ui_thread_percent`）、BVE 全体が使ったコア数（`bve_cores`、グラフィックドライバーの分を含む）、PC のすべてのプログラムが使ったコア数（`all_programs_cores`）です。画面スレッドが 100 % に近くても、待ち合わせの空回りを含むことがあります。`all_programs_cores` が論理プロセッサ数に近いときは、ほかのプログラムと CPU を取り合っています。
- `system_counters` の `cpu_clock` は、CPU が実際に動いていた速さ（定格に対する割合）です。同じ場所なのに日によって FPS が違うときは、`all_programs_cores` と一緒に見比べてください。熱や電力の制限で下がりますが、PC が暇なときにも下がります。画面スレッドが限界の場所では FPS がこの速さにほぼ比例し、実機の例では、同じ場所で 3.5 GHz のとき 43 ms、2.24 GHz のとき 68 ms でした。
- `slowest_frames` は長くかかったフレームの内訳です。`ms` に比べて `ui_thread_cpu_ms` が小さいフレームは、計算ではなく待ちで長くなっています（GPU、ディスク、ほかのプログラムなど）。初めて映る場所では、テクスチャが初めて使われるためとみられる長いフレームが出て、`page_faults` も増えます。CPU 時間は約 16 ms 刻みでしか進まないので、短いフレームでは当てになりません。
- `gc` の `gen2` は .NET の全体のガベージコレクションです。`frame_ms_mean_with_gen2` が大きければ、引っかかりの原因の候補です。

## 実測と推定

| 値 | 種類 |
|---|---|
| フレーム時間、呼び出し数、プロセスのメモリ、GC の回数 | 実測 |
| `*_estimated`（頂点・索引・テクスチャの容量） | 寸法と形式からの計算。VRAM に載っている量でも、プロセスのメモリでもない |
| `system_counters` の `gpu_memory`、`gpu_engine_percent`、`cpu_clock` | Windows の性能カウンターの値（Windows 10 以降） |
| `system_counters` の `clr` | .NET の性能カウンターの値。GC が動いたときにだけ更新される |

同じモデル、メッシュ、テクスチャを何か所から使っていても、合計では 1 回だけ数えます。

`bve_resource_stats(find_duplicates_ms=3000)` は、寸法と形式が同じテクスチャの画素を比べて、中身が同じ組を探します。比べている間 BVE は止まります。時間内に見られなかった数は `not_reached_in_budget` に出ます。

## メモリの見方

BVE の起動時、シナリオの読込前と読込後、シナリオを閉じたときには、自動でスナップショットを取ります。`bve_memory_diff` を引数なしで呼ぶと一覧が出ます。

`private_mb` や .NET のヒープが増えただけでは、メモリリークとは言えません。.NET は空いた領域をすぐには返しません。同じシナリオの完全な再読込を数回くり返し、毎回同じだけ増えるかを見てください。また、読み込んだ直後より、いろいろな場所を映したあとのほうが `private_mb` は大きくなります。比べるときは、同じ場所を同じ順に映してからにしてください。`resources=true` で取った 2 つを比べると、テクスチャとメッシュが入れ替わったのか残っているのかが分かります。メモリを調べるための強制的な GC は行いません。

### 閉じたシナリオが残っていないか

スナップショットの `closed_scenarios_still_in_memory` は、閉じたのにまだメモリにあるシナリオの一覧です。閉じた直後は .NET の後片付け（GC）が済んでいないだけのことが多いので、`gen2_collections_since_close` が 2 以上になっても残っているものを見てください。

`bve_memory_snapshot(objects=true)` は、.NET のオブジェクトをたどって次の 2 つを調べます。`resources=true` を指定し、閉じたシナリオが残っているときは、`objects` を省いても調べます。

- `held`：閉じたシナリオのどの部分が、どのフィールドを通って参照されているか（`path`）
- 型ごとの個数と容量の推定。`outside_scenarios`（シナリオの外）、`current_scenario`（開いているシナリオ）、`only_in_closed_scenarios`（閉じたシナリオだけが使っているもの）に分けます。`large_objects` は 85,000 バイト以上のもので、大きいオブジェクト用のヒープに入ります。

調べている間、BVE は最大で約 10 秒止まります（配置約 78 万個のシナリオで 4〜6 秒）。作業用のメモリも使い、同じシナリオでは .NET のヒープが次の GC まで約 1 GB 増えて見えました。増え方を比べるときは、調べた直後の `gc_heap_mb` を使わず、`objects` の中の数字か、調べる前の値を使ってください。フィールドを読むだけで、BVE やほかのプラグインのコードは動かさず、参照も変えません。ローカル変数、GC ハンドル、ネイティブのコード、一部の静的フィールドからの参照は見えないので、`not_found` は「参照がない」という意味ではありません。`complete` が `false` のときは途中で打ち切っています。

BVE 6.0.7554.619 と BveEX 2.1.51225.1 では、シナリオを読み直すたびに、前のシナリオの配置とモデル（`map_structures` と `models`）が残ることを確かめました。BveEX の `StructureSetLifeProlonger` が読込のたびに `PreviewScenarioCreated` へ処理を足し、外さないためです。残る量はシナリオの大きさで決まり、BVE を再起動すると消えます。

.NET 以外のメモリや、正確な内訳は分かりません。そこは次の外部ツールの仕事です。

- [PerfView](https://github.com/microsoft/perfview)：.NET のヒープの中身、GC の停止時間、CPU の内訳
- [VMMap](https://learn.microsoft.com/sysinternals/downloads/vmmap)：.NET 以外を含むプロセス全体のメモリの内訳
- [Windows Performance Recorder / Analyzer](https://learn.microsoft.com/windows-hardware/test/wpt/)：CPU と GPU の時間の並び

## ファイル

結果は `%LOCALAPPDATA%\BveDevBridge\profiles\<日時>_...\` に書きます。ストアアプリ形式の Claude デスクトップから BVE を起動した場合は、Windows が書き込み先を `%LOCALAPPDATA%\Packages\Claude_<文字列>\LocalCache\Local\BveDevBridge\profiles\` に振り替えます。結果の `files` には実際の場所が入ります。振り替えられた場所のファイルは、Claude デスクトップを削除すると消えるおそれがあります。`summary.json` が現れたら、ほかのファイルもそろっています。モデルの一覧にはファイルの絶対パスが入るので、人に渡す前に確かめてください。自動では消えません。

保存先は、BVE を起動するときの環境変数 `BVE_DEV_BRIDGE_PROFILE_DIR`（ローカルの絶対パス）で変えられます。

## 仕組みと限界

- モデルのファイル名は、DLL が読み込まれた後に BVE が読んだものだけ分かります。
- 描画呼び出しの数は、BVE の Direct3D デバイスの関数表を測定中だけ差し替えて数えます。オーバーレイやキャプチャのソフトが同じ場所を使っているときは、数が欠けることがあり、そのときは `direct3d_entries_taken_by_another_program` が出ます。
- 測れなかった項目は、結果の `hooks` に `unavailable` と理由が出ます。BVE や BveEX の版が変わると起こりえます。
- 信号など、描画のたびにモデルを選ぶものは、ブロックの一覧では `without_model` に数えます。
- `Structure[].PutBetween` の描画が別の内部関数であることなど、BVE の描画内部の知識は [BveShadow](https://github.com/chitte-101/BveShadow)（MIT）の公開ソースに助けられています。コードの流用はありません。
