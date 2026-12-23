# ADR 0007: Windows tray application and local server control

## Status

Accepted, 2026-11-26.

## Context

Shiori already runs as a user process. Users need a visible notification-area
application to inspect and control the MCP server without a terminal. CLI and
stdio bridge processes must remain independent of the tray's lifetime.

## Decision

- Add the Windows Forms `Shiori.Tray.exe` GUI application alongside `shiori.exe`.
  The tray uses the installation's existing language setting and permits one
  instance per installation, user session and port.
- On launch, attach to a healthy server, or start the adjacent `shiori.exe serve`
  without a console when the port is closed. An unhealthy or occupied endpoint
  does not trigger another launch. Checks run every five seconds with bounded
  HTTP and IPC waits. A custom `--port` is supported; the default is 39473.
- The MCP server submenu displays green (running), gray (stopped), yellow
  (checking or changing state), or red (error), with text labels. Explicit
  start/stop actions ask for confirmation. Exit closes only the tray.
- The notification-area icon shows the same state as a lamp in its lower-right
  corner (added in 2.5.7), matching the Itoguruma, Yosuga, KelpieSSH and Moyai
  trays. The embedded application icon is drawn at the system small-icon size;
  the lamp diameter is half the icon width (at least 7 px) with a white ring of
  one seventh of the diameter. Colors are shared with the menu lamp: running
  (40, 190, 70), checking (240, 170, 30), error (215, 50, 45) and stopped
  (150, 150, 150). The icon is rebuilt only when the state changes.
- Add a private named pipe to the Windows HTTP host. Its name includes a hash
  of installation root, user identity and HTTP port. Both ends use
  `PipeOptions.CurrentUserOnly`; Windows checks account and elevation level.
  One-byte requests are limited to status (1) and graceful stop (2); replies
  contain the server PID. Stop calls `IHostApplicationLifetime.StopApplication`.
  It does not terminate processes by name, kill the server, or stop bridges.
- A legacy server without this pipe can be monitored but cannot be stopped
  through the tray. The user must update/restart that server separately.
- MSI and ZIP contain both applications. MSI's existing AUTOSTART choice
  registers a per-user Task Scheduler logon task (since 2.5.8; HKCU Run before).
  Explorer processes the Run key, so a crash of Explorer during sign-in left the
  tray and server stopped; the Task Scheduler service does not depend on
  Explorer. The task runs `Shiori.Tray.exe` with the user's interactive token,
  least privilege, normal priority and no time limit. Its name contains the user
  SID because task names are shared by all users. `shiori autostart` owns the
  registration and the installer calls it. A per-user Start menu shortcut allows manual
  startup. Configuration and data preservation follow ADR 0006.

## Alternatives

- Integrate GUI hosting into the CLI: rejected because GUI and console subsystem
  behavior would interfere with command-line and stdio use.
- Stop every process named shiori: rejected because this also kills MCP bridges
  and unrelated installations.
- Add HTTP shutdown: rejected because control need not be exposed to browser
  requests or share MCP token permissions.

- Keep the Run key as a second entry: rejected because two registrations would
  have to be kept in sync and the task alone covers a normal sign-in.
- Run the server as a Windows service: rejected because it needs administrator
  privileges and the server uses per-user settings and DPAPI data.

## Security and operations

No administrator privileges or Windows service are required. Control is scoped
to the installation and current user; HTTP MCP authentication is unchanged.
IPC requests time out after two seconds, health checks after five seconds;
startup waits at most 120 seconds and shutdown at most 15 seconds. Cold startup
on the development Windows host exceeded the initial 15-second deadline, so
startup uses the longer bounded wait. No automatic restart occurs after an
explicit stop or crash. The automatic start at tray launch is the exception:
when the launched server exits before it becomes healthy, for example because a
registered drive is not ready yet, the tray tries again up to five times after
10, 20, 40, 60 and 60 seconds. A start or stop from the menu cancels the
remaining attempts. The server writes the reason for ending with an error to its
own log because the tray does not capture its standard error: the server may
outlive the tray, so it must not depend on a pipe owned by the tray.
Tray failures are logged to `logs/shiori-tray.log` and shown with an application
error dialog. The existing server writes its own logs. If the tray starts before
the taskbar exists, Windows Forms adds the icon when Explorer creates the
taskbar. Registration failure fails the installation; `AUTOSTART=0` avoids it on
computers where policy forbids tasks. A logon is needed to exercise MSI autostart; building an MSI does not alter the installed application.

## Implementation and verification

`Shiori.Tray` supplies the menu, health probe and controller. `ServerControl`
defines the client protocol, and `ServerControlService` handles server requests.
Tests cover control isolation, status/stop behavior, invalid requests, health
validation, language resources, port arguments, lamp colors and the tray-icon lamp position and size. Windows package
builds verify self-contained publishing and MSI validation. README and CONFIG
describe startup, controls, legacy behavior and the independent tray lifetime.

References: [NotifyIcon](https://learn.microsoft.com/en-us/dotnet/desktop/winforms/controls/notifyicon-component-overview-windows-forms),
[CurrentUserOnly](https://learn.microsoft.com/en-us/dotnet/api/system.io.pipes.pipeoptions?view=net-10.0).
