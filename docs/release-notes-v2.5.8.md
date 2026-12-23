# Shiori v2.5.8

Shiori v2.5.8 starts the tray at sign-in through Windows Task Scheduler.

## Changed

- The installer registers a per-user Task Scheduler entry instead of the `Run`
  registry key. Explorer processes the `Run` key, so the tray and the MCP server
  did not start when Explorer crashed during sign-in. Task Scheduler does not
  depend on Explorer. Administrator privileges are not required.
- Upgrading removes the old `Run` entry. Uninstalling removes the task.

## Added

- `shiori autostart <enable|disable|status>` registers, removes or shows the
  sign-in task. ZIP installations can use it to enable autostart.

## Compatibility

- No database, configuration or MCP tool changes. The database schema version
  stays 5.
- As before, installing or upgrading enables autostart unless it is cleared in
  the setup wizard or `AUTOSTART=0` is passed.
