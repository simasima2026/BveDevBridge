# リリース手順

Windows の信頼済み環境で、対象コミットからビルドする。旧版の DLL/MCPB を流用しない。

1. python -m unittest discover -s tests
2. dotnet build src/BveDevBridge/BveDevBridge.csproj -c Release -p:BveDir="C:\Program Files\mackoy\BveTs6"
3. 空の一時ステージングフォルダに BveDevBridge.dll とルートの LICENSE だけをコピーし、ZIP にする。
4. MCPB 用の空のステージングフォルダに mcpb/manifest.json、LICENSE、server/bve_mcp.py、server/bve_cli.py だけをコピーする。
5. npx @anthropic-ai/mcpb pack <ステージングフォルダ> <出力ファイル.mcpb> を実行する。
6. 両方の ZIP を展開して内容を確認する。MCPB の LICENSE はルートの LICENSE と一致させる。第三者 DLL、PDB、個人設定、認証情報は含めない。
7. DLL の PE デバッグディレクトリ、文字列、アセンブリ参照を確認する。個人パスを含む場合はビルド設定を修正して再ビルドする。
8. Get-FileHash -Algorithm SHA256 で両配布物のハッシュを取得し、Release に記載する。
9. Windows/BVE 6/BveEX 2.1 で通常操作、既定・カスタム画像保存先（不正な設定、UNC、ネットワークドライブ、ドライブ直下、出力先外への書き込みを拒否）、既存ファイルの保護、リパースポイント拒否、異常な画像サイズ、プロセス確認失敗時の拒否、DLL 更新既定無効を試験する。
10. 新しいタグ・Release として配布する。既存 Release は安全対策前の版であることを明示する。

DLL ZIP と MCPB の双方に MIT LICENSE を含める。BVE、BveEX、SlimDX などの依存バイナリは配布しない。
