# Shiori v2.5.4

Shiori v2.5.4 records the notification-area application's lifecycle in its
log, so that a stopped tray or server can be traced to its cause.

## Added

- `logs\shiori-tray.log` records tray startup (version, process, port and
  system uptime), a second tray exiting because one is already running, the
  exit reason (Exit selected from the tray menu or the Windows session
  ending), server start and stop requests from the tray menu, the server state
  found at tray startup, and changes of server state.
- Tray log lines use the server log layout:
  `date [level] [Tray] message file（line）`, with exception details after
  ` | Exception:`.

## Compatibility

- No database, configuration or MCP tool changes. The database schema version
  stays 5.
