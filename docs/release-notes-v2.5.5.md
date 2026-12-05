# Shiori v2.5.5

Shiori v2.5.5 keeps the notification-area application from reporting a
running server as failed when one health check is slow.

## Fixed

- A single health check that times out while the server is running, for
  example under heavy CPU load, no longer turns the tray status to an error.
  The tray shows an error only after two consecutive checks fail.
- The server log no longer receives an information line for each `/health`
  request made by the tray every few seconds. ASP.NET Core log output is
  limited to warnings and errors.

## Compatibility

- No database, configuration or MCP tool changes. The database schema version
  stays 5.
