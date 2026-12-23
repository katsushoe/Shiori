# Shiori

[English](README.md) | [日本語](README.ja.md)

Shiori is a fast, local-first file search server for AI agents. It
indexes file names, paths, and metadata without opening file contents.
The server exposes a single Streamable HTTP MCP endpoint and keeps every
workspace index isolated by workspace ID in one SQLite database.

Product version: `2.4.2`.

## Getting Started

1. Install Shiori using one of the methods below.
2. Register the allowed workspaces.
3. Build the initial index for each workspace.
4. Start the server and connect your AI agent.

## Installation

### Windows tray application (development build)

Development Windows packages include `bin\Shiori.Tray.exe`. After installation, open
**Shiori** from the Windows Start menu. For ZIP installations, open that executable
from the extracted `bin` folder. It starts the MCP server without a console, or
attaches to the server already running on port 39473. MSI's **Start Shiori
automatically when I log on** option starts the tray at logon through Task
Scheduler. For ZIP installations, run `shiori autostart enable`.

Right-click the Shiori notification-area icon (inside the taskbar's hidden-icons
menu if necessary). **MCP server** contains status, **Check status**, **Start** and
**Stop**. Green means running, gray stopped, yellow checking, and red an error.
Start and Stop ask for confirmation. **Indexes** lists every registered workspace
root when opened, with its state, for example `E: (rebuilding index 45%)` or
`F:` when the index is ready; an interrupted build shows `interrupted`. Select
a root to open it in Explorer. Configuration and logs folders can also be
opened from this menu. **Exit tray (keep server running)** closes only the tray;
use **MCP server > Stop** first if you also want to stop the server.

Older servers without local control support show health but have Stop disabled;
update and restart the server to enable it. See [CONFIG](CONFIG.md) for custom
ports and [ADR 0007](docs/adr/0007-windows-tray-application.md) for the design.

### Windows installer

Download `shiori-v2.4.2-win-x64-setup.msi` from the
[latest release](https://github.com/katsushoe/Shiori/releases/latest), run it,
and keep **Add Shiori to the current user's PATH** selected. The installer is
self-contained, installs only for the current user, and uses `bin`, `config`,
`logs`, and `data` below the selected installation root. The installer adds
`bin` to PATH and can be removed from Windows **Installed apps**. Configuration,
logs, and data remain after uninstall. Open a new terminal after installation.
Setup asks for the application language and stores the selection in
`config\shiori.ini`.

```powershell
shiori doctor
```

### ZIP binary

Download `shiori-v2.4.2-win-x64.zip` from the latest release, verify the adjacent
SHA-256 file, extract it to a permanent installation root, and add its `bin`
directory to your user `PATH`. The ZIP contains the same standard directory
layout as the installer and does not require a separate .NET installation.

```powershell
$expected = (Get-Content .\shiori-v2.4.2-win-x64.zip.sha256).Split()[0]
$actual = (Get-FileHash .\shiori-v2.4.2-win-x64.zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $expected) { throw "Checksum mismatch" }
```

### Build from source

Install the .NET 10 SDK, Rust stable toolchain, Visual Studio 2022 C++ Build
Tools, Git, and optionally the WiX Toolset CLI (`dotnet tool install --global
wix`). Then clone and build:

```powershell
git clone https://github.com/katsushoe/Shiori.git
Set-Location Shiori
cargo build --release --manifest-path .\native\shiori-engine\Cargo.toml
dotnet restore .\Shiori.slnx
dotnet build .\Shiori.slnx --configuration Release --no-restore
dotnet test .\tests\Shiori.Core.Tests\Shiori.Core.Tests.csproj --configuration Release --no-build
.\scripts\Publish-Windows.ps1 -Version 2.4.2
```

The publish script writes the installer, ZIP, and checksum files to
`artifacts/`. Use `-SkipInstaller` when the WiX Toolset CLI is not installed.

## Configuration

Register every directory that the MCP server may access.

```powershell
shiori workspace add F:\Projects\ProjectA
shiori workspace add F:\Projects\ProjectB
shiori doctor
```

No token setup is required: Shiori generates the MCP bearer token on first use
and stores it encrypted with Windows DPAPI for the current user. Registered
workspaces are the MCP access boundary. See [CONFIG.md](CONFIG.md) for every
setting.

## Usage

### Register and Build the Initial Index

Register each workspace before the first search. Registration automatically
builds its independent index:

```powershell
shiori workspace add F:\Projects\ProjectA
shiori workspace add F:\Projects\ProjectB
shiori index status F:\Projects\ProjectA
```

Shiori counts included directories before indexing and prints directory-level
progress as percentage, completed/total directories, and the current absolute
file path. Index updates are explicit CLI operations, not MCP
operations. Directory checkpoints are stored in SQLite. If indexing is
interrupted, the server detects the unfinished generation at startup and
resumes it in the background without replacing the last complete index.
After successful publication, `index status` and the MCP `index_status` tool
return `indexed_directories` from persisted SQLite state without rescanning the workspace.

CLI `version`, `workspace list`, `index status`, and `find` correspond to the
MCP read tools. `find` searches all registered workspaces when `--allow` is
omitted and accepts repeated `--allow` options for a selected set.

### Start and Connect

```powershell
shiori serve --port 39473
```

The MCP endpoint is `http://127.0.0.1:39473/mcp`. Generate client configuration
with `shiori config claude` or `shiori config codex`; both start the `shiori mcp`
stdio bridge, which reads the protected token and relays requests to the
server, so no token is embedded. The server can start with
no registered workspaces; workspace listing and health checks remain available,
while searches return no results until a workspace is registered.

Authenticated MCP clients can also add or remove workspaces, build indexes,
run diagnostics, and generate client configuration. On Windows, adding a workspace
through MCP makes the MCP server directly open Windows Terminal to display indexing
progress and a completion message with the indexed file count after the index is
successfully published. Adding a workspace expands the server's local filesystem
access boundary, so run Shiori under a Windows account that untrusted users
cannot access.

## Documentation

- [CLI command reference](COMMANDS.md)
- [Configuration reference](CONFIG.md)
- [Package inventory](PACKAGES.md)
- [MCP setup guide](MCP_SETUP.md)
- [Security policy](SECURITY.md)
- [Architecture](docs/architecture.md)
- [Specification (Japanese)](docs/specification.ja.md)
- [Multi-workspace coordination ADR](docs/adr/0002-multi-workspace-coordination.md)

## Security

Shiori listens only on loopback, requires bearer authentication for MCP, and
rejects access outside explicitly allowed workspace roots. The bearer token is
stored encrypted and never appears in client configuration.

## License

Shiori is licensed under the [MIT License](LICENSE).
