# Shiori v2.5.9

Shiori v2.5.9 retries the automatic server start at sign-in.

## Fixed

- The tray tried to start the server only once at sign-in. When the server
  exited during that start, it stayed stopped until the next sign-in. The tray
  now tries again up to five times, waiting 10, 20, 40, 60 and 60 seconds, and
  shows an error dialog only after the last attempt fails. Starting or stopping
  the server from the menu cancels the remaining attempts.
- The reason why the server ended with an error is now written to the server
  log. It was written only to standard error, which is not visible when the
  tray starts the server.

## Compatibility

- No database, configuration or MCP tool changes. The database schema version
  stays 5.
- As before, installing or upgrading enables autostart unless it is cleared in
  the setup wizard or `AUTOSTART=0` is passed.
