# Shiori v2.5.6

Shiori v2.5.6 makes the notification-area application start the server after
sign-in even when the PC is too busy to answer its first check.

## Fixed

- When the tray's first health check timed out right after sign-in, the tray
  treated the server state as unknown, did not start it, and left it stopped.
  The tray now checks again at each periodic check until it can tell whether
  the server is running or stopped, and starts the server once it is found
  stopped. No second server process is started while the state is unknown.
- Starting or stopping the server from the tray menu cancels the pending
  automatic start, so a server stopped by the user is not restarted.

## Compatibility

- No database, configuration or MCP tool changes. The database schema version
  stays 5.
