# Getting started

[Русский](Getting-started-RU.md) · [Home](Home.md)

## Install

1. Open [the latest release](https://github.com/i218/ServerPanel/releases/latest).
2. Download `ServerPanel-<version>-win-x64.zip`. The Relay and SecurityTool packages are separate optional components.
3. Extract the whole archive into a permanent writable folder, then run `ServerPanel.App.exe`. The Windows x64 package is self-contained.
4. Keep `docs/` and both README files with the package for offline instructions.

## Tray and navigation

The panel lives in the system tray. Closing or minimizing its window hides it; API and monitoring continue. Click its tray icon to reopen it. **Exit / Выход** in the tray shuts the panel down. It does not send Stop/Kill to managed services. Enabled stdin pipes close on panel exit, so programs that exit on EOF may stop.

- **Overview**: registered hosts, categories, search, live metrics and details.
- **Services**: local executable profiles.
- **Events**: retained process events and host messages.
- **Settings**: backups, updates, login startup, account administration and remote-access settings.

Select a row and open Status or Output. Commands and Messages are separate tabs below host controls. Heartbeat/output events refresh the GUI automatically.

## Data and configuration

| Setting | Default |
|---|---|
| `SERVERPANEL_DATABASE_PATH` | `%LOCALAPPDATA%\ServerPanel\serverpanel.db` |
| `SERVERPANEL_API_PORT` | `5088`, loopback |
| `SERVERPANEL_RETENTION_DAYS` | `30`, supported range 1–3650 |

Set environment overrides before starting the panel. Diagnostic port `0` selects an available port; do not use it as a permanent client address. Check ownership before changing a permanent port.

The host API is `http://127.0.0.1:5088`. It is local and has no separate authentication. Use `localhost`, `127.0.0.1` or `[::1]`; custom Host headers are rejected. Use the documented optional [remote routes](../remote-panel.md) for external clients.

Launch without environment overrides for a normal installation. Launching a second panel for the same Windows user/session is prevented; Exit the previous instance first when moving installations.

## Choose a workflow

- Own the executable and want the panel to launch it: [Local services](Local-services.md).
- Already have a bot/server/bridge: [Host integration](Host-integration.md).
- Need network-wide grouping: [Host trees](../host-hierarchy.md).
- Need access from another device: start with [Accounts](../accounts.md).

[Backup before migration](Backup.md) · [Updater](../auto-update.md) · [Troubleshooting](Troubleshooting.md)
