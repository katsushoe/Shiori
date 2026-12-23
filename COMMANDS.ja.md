# Shioriコマンドリファレンス

Shiori v2はファイル名とパスの検索だけを提供します。インデックス処理は
ファイル本文を開かず、ディレクトリエントリとファイルメタデータを読み取ります。

## CLI

### `shiori version`

MCPの`get_version`と同じサーバー名および4要素バージョンを返します。

### `shiori find`

```powershell
shiori find [<クエリ>] [--name-starts-with <文字列>] [--name-ends-with <文字列>] [--allow <絶対ディレクトリ> ...] [--limit <1-100>]
```

作成済みSQLiteインデックスを検索します。`<クエリ>`はファイル名または相対パスの
どこかに含まれる文字列に一致します。`--name-starts-with`と`--name-ends-with`は
ファイル名の先頭と末尾だけに一致します（例: `--name-starts-with Thunderbird`、
`--name-ends-with .cs`）。条件は1つ以上指定し、指定したすべての条件に一致する
ファイルを返します。英字の大文字・小文字は区別せず、`%`と`_`は文字どおりに扱います。
`--allow`を省略すると全登録ワークスペースを検索します。複数指定すると選択した
集合を検索し、結果とワークスペース別エラーはMCPの`search_files`と一致します。

### `shiori index build`

```powershell
shiori index build --allow <絶対ディレクトリ>
```

除外後のディレクトリ数を数え、`完了数/総数 (パーセント)`形式で進捗を表示し、
新しいインデックス世代を公開します。メタデータは上限付きバッチでSQLiteへ
逐次保存します。失敗した場合も直前の正常なインデックスを検索できます。

### `shiori index rebuild`

`index build`と同じ可視化・逐次保存方式でインデックスを明示的に再構築します。

### `shiori index status`

ワークスペースID、状態、ファイル数、インデックス版、走査日時を返します。

### ワークスペースおよびサーバー

```powershell
shiori workspace add <絶対ディレクトリ>
shiori workspace list
shiori workspace remove <名前、ID、絶対ディレクトリ>
shiori doctor
shiori stats [--days <1-3650>]
shiori config claude [--port <1-65535>] [--name <サーバー名>]
shiori config codex [--port <1-65535>] [--name <サーバー名>]
shiori config init [--language <en-US|ja-JP>]
shiori autostart <enable|disable|status>
shiori serve [--port <1-65535>]
shiori mcp [--port <1-65535>]
```

`serve`はループバックのMCPサーバーを起動し、初回起動時に保護されたMCPトークンを
作成します。`mcp`はMCPクライアントが起動するstdioブリッジで、保護された
トークンを読み込み、標準入出力の改行区切りJSON-RPCを
`http://127.0.0.1:<port>/mcp`へ中継します。`config claude`と`config codex`は
`shiori mcp`を起動するクライアント設定を出力します。`config init`は
`config\shiori.ini`が存在しない場合だけ指定言語で作成します。インストーラーが
これを実行するため、アップグレード時も既存の設定を保持します。

`autostart enable`は、現在のユーザーのサインイン時に同じフォルダーの
`Shiori.Tray.exe`を起動するタスクを、タスクスケジューラへ登録します。管理者権限は
不要です。`autostart disable`は登録を削除し、`autostart status`は登録の有無を
表示します。インストーラーも同じコマンドを実行します。

`workspace add`はワークスペースを登録し、コンソールに進捗を表示しながら
インデックスを自動的に再構築します。登録済みワークスペースがMCPアクセス境界です。
`workspace remove`は登録とインデックスの両方を削除します。
移行した複数ワークスペースで名前が重複する場合は、IDまたは絶対パスを指定します。

`stats`は`serve`が保存したMCPツールの使用統計を出力します。内容は`usage_stats`
ツールと同じです。`--days`を指定すると直近の日数に絞り込みます。

## MCPツール

- `get_version`: 稼働中のShiori名とバージョンを返します。
- `workspace_list`: 許可ワークスペースとデータベースを列挙します。
- `index_status`: 許可ワークスペース1件のインデックス状態を返します。
- `search_files`: 1件、複数、または全許可ワークスペースを検索します。
  `query`、`nameStartsWith`、`nameEndsWith`は`shiori find`と同じ意味で、1つ以上必要です。
- `workspace_add`: ディレクトリを登録し、稼働中のアクセス境界へ追加します。
  WindowsではMCPサーバーがWindows Terminalを直接起動し、初回インデックスの
  作成進捗を表示します。Windows以外ではMCP要求内で初回インデックスを作成します。
  Windowsで中断されたインデックスも次回のMCPサーバー起動時にTerminalで再開し、
  エラー終了時は進捗行の次行へ中断理由を表示します。
  先頭行には対象ワークスペースを表示し、2行目以降は進捗率と各ファイルの
  フルパスを1行ずつ表示します。
- `workspace_remove`: 稼働中サーバーからワークスペースとインデックスを削除します。
- `index_build`: ワークスペースのインデックスを作成して公開します。
- `index_rebuild`: ワークスペースのインデックスを再構築して置換します。
- `doctor`: Native、SQLite、ディレクトリ、設定、Token、ワークスペースを診断します。
- `usage_stats`: ツールごとの呼び出し回数、エラー数、キャンセル数と、応答時間の
  平均・95パーセンタイル・最大値を返します。`days`で直近の日数に絞り込みます。
- `config_claude`: Claude Code用MCP設定を生成します。
- `config_codex`: Codex用MCP設定を生成します。

検索4 Toolと診断・統計・設定4 Toolは読み取り専用です。ワークスペースおよび
インデックス管理ToolはローカルSQLiteを変更し、全MCP要求と同じBearer Tokenを
必要とします。`workspace_add`はファイルシステムのアクセス境界を拡張します。
`serve`と`mcp`はMCPホストとその中継ブリッジを起動するためCLI専用です。
