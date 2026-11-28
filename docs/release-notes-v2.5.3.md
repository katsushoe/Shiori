# Shiori v2.5.3

Shiori v2.5.3 adds a Windows notification-area application, MCP tool usage
statistics, and whole-drive indexing that skips unreadable folders.

## Added

- Windows notification-area application with localized MCP server status,
  start/stop controls, configuration/log folders and independent tray exit.
  A current-user-only named pipe stops the server gracefully. The installer
  starts the tray at logon and adds a Start menu shortcut.
- The tray **Indexes** submenu lists registered workspace roots with their
  index state, read when the submenu opens.
- Every MCP tool call is logged as `[ToolUsage][<tool>] outcome=... elapsedMs=...
  client=...` and saved to the `tool_usage_events` table of `shiori.db`. Tool
  arguments are not stored.
- MCP `usage_stats` and `shiori stats [--days <1-3650>]` report per-tool call,
  error and cancellation counts and average, 95th percentile and maximum
  response times.

## Fixed

- SQLite schema migration can wait for a concurrent writer before reading the
  schema. A later request retries engine initialization after a failed open.
- Indexing a whole drive no longer stops at folders the user cannot read, such
  as `Config.Msi`; they are skipped. An unreadable workspace root still fails.
- Indexing a drive in use no longer fails when folders are created or deleted
  during the scan; the directory pre-count is only a progress estimate.
- Only one index build runs per workspace: the engine holds a lock file under
  `data\locks` while building, a second build fails with "an index build is
  already running", and the server no longer resumes a workspace whose build
  is still running. The tray uses the same lock to tell running from interrupted.
- Opening an up-to-date workspace no longer takes the database write lock, so
  `index status`, search and the tray do not wait for a running index build.

## Compatibility

- The database schema version stays 5. The new table is ignored by older
  versions, and existing indexes remain valid.
