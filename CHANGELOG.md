# Changelog

All notable changes to Shiori are documented in this file.

## [Unreleased]

## [2.5.9] - 2026-12-24

### Fixed

- The tray tried to start the server only once at sign-in. When the server
  exited during that start, it stayed stopped until the next sign-in. The tray
  now tries again up to five times, waiting 10, 20, 40, 60 and 60 seconds, and
  shows an error dialog only after the last attempt fails.
- The reason why the server ended with an error is now written to the server
  log. It was written only to standard error, which is not visible when the
  tray starts the server.

## [2.5.8] - 2026-12-23

### Added

- `shiori autostart <enable|disable|status>` manages the Task Scheduler entry
  that starts the tray at sign-in, including for ZIP installations.

### Changed

- The installer now starts the tray at sign-in through a per-user Task
  Scheduler entry instead of the `Run` registry key. Explorer processes the
  `Run` key, so the tray did not start when Explorer crashed during sign-in.
  Upgrading removes the old `Run` entry.

## [2.5.7] - 2026-12-08

### Added

- The notification-area icon now shows the server state as a lamp in its
  lower-right corner: green (running), yellow (checking), red (error) or gray
  (stopped). Before this change the state was visible only in the tray menu.
  The lamp size and colors match the other Akatsukisoft tray applications, and
  the menu lamp uses the same colors.

## [2.5.6] - 2026-12-06

### Fixed

- The tray now starts the server after sign-in even when its first check
  times out under heavy load. Until a check shows the server running or
  stopped, each periodic check decides again, and the server is started once
  it is found stopped. Before this fix the tray left the server stopped.
- Starting or stopping the server from the tray menu cancels the pending
  automatic start.

## [2.5.5] - 2026-12-05

### Fixed

- The tray no longer shows an error when a single health check times out
  while the server is running, for example under heavy CPU load. It shows an
  error only after two consecutive checks fail.
- The server no longer writes an information line to its log for every
  `/health` request from the tray; ASP.NET Core logs are limited to warnings.

## [2.5.4] - 2026-12-03

### Added

- The tray log `logs\shiori-tray.log` records tray startup, the exit reason
  (tray menu Exit or Windows session ending), server start and stop requests
  from the tray, the server state at tray startup and server state changes.
  Lines use the server log layout.

## [2.5.3] - 2026-11-28

### Added

- Windows notification-area application with localized MCP server status,
  start/stop controls, configuration/log folders and independent tray exit.
- Current-user-only named pipe for graceful server control. The Windows
  installer starts the tray at logon and adds a Start menu shortcut.
- Tray **Indexes** submenu listing registered workspace roots with their index
  state (building, rebuilding with progress, interrupted or not indexed).
- MCP tool usage history: every tool call is logged with its outcome, response
  time and calling client, and saved to the `tool_usage_events` table of
  `shiori.db`. The `usage_stats` tool and `shiori stats` report per-tool call,
  error and cancellation counts and average, 95th percentile and maximum
  response times.

### Fixed

- SQLite schema migration acquires the write transaction before reading the
  schema, so a concurrent writer can finish without causing a read-to-write
  lock failure. A subsequent request can retry a failed engine open.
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

## [2.4.2] - 2026-09-25

### Added

- Added file-name prefix and suffix search: `nameStartsWith` / `nameEndsWith`
  for MCP `search_files`, and `--name-starts-with` / `--name-ends-with` for
  `shiori find`. `query` is now optional when a name condition is given.
- The native engine ABI is now version 7.

## [2.4.1] - 2026-09-24

### Added

- Added `shiori config init [--language <en-US|ja-JP>]`, which creates
  `config\shiori.ini` only when it does not exist.

### Fixed

- MSI upgrades no longer delete `config\shiori.ini`. The installer stopped
  managing the file through the IniFile table, calls `shiori config init`
  instead, and removes the previous version after installing the new one.

## [2.4.0] - 2026-09-24

### Changed

- Shiori no longer reads environment variables. See
  [ADR 0005](docs/adr/0005-no-environment-variables.md).
- The MCP bearer token is generated automatically and stored in
  `config\mcp-token.bin`, encrypted with Windows DPAPI for the current user.
  `SHIORI_MCP_TOKEN` is no longer used.
- MCP clients connect through the new `shiori mcp` stdio bridge.
  `shiori config claude` and `shiori config codex` now generate stdio
  configuration; regenerate existing client entries.
- The data directory is fixed to `<install-root>\data`; `SHIORI_DATA_HOME` is
  no longer used.
- Indexing exclusions moved from `SHIORI_EXCLUDE_PATTERNS` to
  `index.exclude_patterns` in `config\shiori.ini`.
- The native engine ABI is now version 6.

## [2.3.10] - 2026-08-29

### Changed

- Updated the product version for the validated Windows installer build.
- Removed the unsupported macOS CI and packaging workflow. Windows remains the
  only officially supported distribution platform.

### Fixed

- Preserved the existing language setting during MSI upgrades.

## [2.3.9] - 2026-08-29

### Added

- Added `elapsedMilliseconds` to `search_files` responses so AI clients can
  report Shiori's internal indexed-search duration separately from MCP latency.

### Fixed

- Corrected the WiX dialog sequence used by interactive MSI installations.
- Added compliant per-user component key paths and directory cleanup metadata
  so MSI validation no longer reports ICE03, ICE38, or ICE64 errors.

## [2.3.8] - 2026-08-26

### Added

- Added MCP server instructions that explain Shiori's purpose, recommended
  search workflow, content-search limitation, and mutation safety rules.
- Added the `shiori_guide` MCP prompt with practical search, index maintenance,
  workspace administration, and safety guidance.

## [2.3.7] - 2026-08-25

### Added

- Added a per-workspace search summary with indexed directory and file counts,
  OK/NG result, returned hit count, index status, and a Markdown table.
- Added structured confirmation actions when an initial index must be built or
  an interrupted index must be resumed before searching.

### Changed

- Changed product and installer publisher metadata to Akatsukisoft.
- Broadened the documented target from AI coding agents to AI agents.

### Fixed

- Embedded the application cabinet in the MSI so the installer is a complete
  standalone release asset.

## [2.3.6] - 2026-08-23

### Changed

- Changed localized index progress output to show percentage,
  completed/total directories, and the current absolute file path.

## [2.3.5] - 2026-08-23

### Added

- Added the persisted indexed directory count to CLI and MCP index status output.

### Changed

- Changed CLI index status, build, and rebuild commands to use one positional
  workspace argument while retaining the legacy `--allow` form for compatibility.

## [2.3.4] - 2026-08-23

### Fixed

- Added a localized completion message with the indexed file count after an
  index is successfully published in Windows Terminal.
## [2.3.3] - 2026-08-23

### Fixed

- Changed interrupted Windows indexes to resume in Windows Terminal and ensured
  indexing errors appear on a separate visible console line.
- Changed Terminal indexing output to start with the workspace path and then show
  one percentage and absolute file path per line.

## [2.3.1] - 2026-08-23

### Changed

- Changed MCP workspace registration on Windows to launch the initial index in
  Windows Terminal so progress remains visible to the local user.

## [2.3.0] - 2026-08-23

### Added

- Added authenticated MCP tools for workspace add/remove, index build/rebuild,
  diagnostics, and Claude Code/Codex configuration generation.
- Updated the live workspace access boundary immediately after MCP workspace
  registration changes.

## [2.2.0] - 2026-08-23

### Added

- Added CLI `version` and multi-workspace `find` support matching all MCP
  read tools and their structured search response.

## [2.1.1] - 2026-08-22

### Fixed

- Allowed the MCP server to start with no registered workspaces while keeping
  unregistered workspace access denied.

## [2.1.0] - 2026-08-22

### Added

- Added persistent directory checkpoints and automatic background resumption
  of interrupted index generations when the server restarts.

### Changed

- Replaced environment-variable workspace authorization, the JSON registry,
  and per-workspace database files with one central SQLite database.
- Changed `workspace remove` to cascade-delete only the selected workspace's
  generated index rows.

## [2.0.1] - 2026-08-22

### Changed

- Changed `workspace add` to automatically rebuild the workspace index while
  displaying directory-level progress in the console.

## [1.2.0] - 2026-08-21

### Added

- Added bounded Git-aware ranking that favors tracked and recently changed
  files while preserving search match quality and non-Git fallback behavior.

## [1.1.4] - 2026-08-21

### Added

- Added English and Japanese CLI resources for help, diagnostics, and errors.
- Added installer language selection and persisted the selected language in
  `config/shiori.ini`.

### Changed

- Replaced the Inno Setup Windows installer with a WiX Toolset MSI
  (`installer/Shiori.wxs`), keeping the same per-user install location,
  `bin`/`config`/`logs`/`data` layout, and PATH registration.
- Changed `get_version` to return the four-part assembly version.
- Updated the WiX build to accept the WiX Toolset v7 OSMF terms explicitly and
  use UTF-8 for installer text.

## [1.1.3] - 2026-08-17

### Added

- `get_version` MCP tool returning the running Shiori server name and version.

### Documentation

- Added package and security references required by the shared documentation standard.
- Reworked MCP client setup around explicit values, scope, alternatives, and staged verification.
- Standardized README sections, command labels, and specification heading hierarchy.

## [1.1.2] - 2026-08-17

### Changed

- Standardized Windows installations and ZIP packages on `bin`, `config`,
  `logs`, and `data` directories beneath the selected installation root.
- Changed the installed default workspace registry and index location to the
  installation `data` directory while retaining `SHIORI_DATA_HOME` overrides.
- Added writable standard-directory diagnostics to `shiori doctor`.
- Bundled ripgrep 15.2.0 in Windows packages and made the native engine prefer
  the bundled executable before falling back to `PATH`.

## [1.1.1] - 2026-08-17

### Added

- Windows x64 installer with per-user installation, optional PATH registration,
  and clean uninstall support.
- Dedicated CLI command and runtime configuration reference documents.

### Changed

- Windows ZIP and installer packages are self-contained and no longer require a
  separately installed .NET runtime.
- Reorganized the README around installation, initial configuration, and the
  first index build.

## [1.1.0] - 2026-08-17

### Added

- Multi-workspace file-name and path search with bounded parallel coordination.
- Synchronous `update_indexes` MCP tool for selected or all allowed workspaces.
- Tree-sitter AST pattern search for all supported parser languages.
- C# definition, reference, implementation, caller, and callee navigation through LSP.
- Workspace-tagged results and structured per-workspace partial failures.

### Changed

- Positioned indexed file search as Shiori's primary capability, with code search and navigation as secondary capabilities.
- Native ABI advanced to version 2 for AST search support.
- MCP file search can target one, several, or all configured workspaces.

## [1.0.0] - 2026-08-16

### Added

- Streamable HTTP MCP server with bearer-token authentication.
- File, text, symbol, outline, index, workspace, and unified search tools.
- Persistent SQLite indexing, FTS5, Tree-sitter symbols, and file watching.
- C# host with a versioned Rust Native DLL search engine.
- Claude Code and Codex configuration generation and verified integration.
- Windows diagnostics and framework-dependent x64 release packaging.
