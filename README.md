# ServerPanel

**English** | [Русский](README.ru.md)

[Wiki](https://github.com/i218/ServerPanel/wiki) · [Getting started](https://github.com/i218/ServerPanel/wiki/Getting-started) · [Host integration](https://github.com/i218/ServerPanel/wiki/Host-integration)

A local desktop panel built with C# 14 / .NET 10 and Avalonia 12 for monitoring and managing application hosts.

ServerPanel is intended for small services on one machine: bots, websites, background applications, and dedicated game servers.

## Features

- Nested host trees and explicit controller-owned branch commands; ANSI/Minecraft output, prefix suppression and console category filters. [Connection guide](docs/host-hierarchy.md).
- In-panel account/invitation/session administration and personal audit in Settings, including protected remote-access configuration and owner-key setup. [GUI guide](docs/accounts.md#desktop-management-from-1210).
- Separate Commands / Messages tabs below host controls, with independent scrolling. Activity ages use readable days/hours/minutes and an exact timestamp tooltip.
- Optional invitation-only device-key accounts, viewer/operator/owner roles, session revocation, personal audit, pre-authentication limits and signed commands/snapshots/results across direct API and relay. [Setup and SecurityTool](docs/accounts.md).
- Optional direct/relay Start/Stop/Restart for managed profiles and registered hosts, with separate operator credentials, durable deduplication and result lookup. [Remote control](docs/remote-control.md).
- Optional standalone Windows/Linux snapshot relay and outbound panel connector for NAT access, independent of direct reading. [Deployment](docs/relay.md).
- Optional web/Android foundation: authenticated read-only API, platform-neutral connection library and domain/IP/VPN/relay endpoint profiles. [Setup and current boundaries](docs/remote-panel.md).
- Minimize-to-tray, non-overlapping console scrollbars, return bookmarks and explicit follow-tail scrolling. [Navigation](docs/инструкции/консольный-ввод.md).
- Consecutive duplicate output stacks with first–last time and repeat count; raw logs remain intact.
- Grouped/color-coded output and explicit console input for locally started services and opt-in clients. [Console protocol and limitations](docs/инструкции/консольный-ввод.md).
- Automatic updates from public GitHub Releases: SHA-256 verification, database backup and tray-only unattended installation. [Details and recovery](docs/auto-update.md).
- A dashboard with `ONLINE / STALE / OFFLINE` status indicators.
- CPU, memory, request volume, error rate, uptime, health, version, and aggregated host statistics.
- An embedded HTTP API at `http://127.0.0.1:5088`.
- A `start`, `stop`, and `restart` command queue with leases, acknowledgements, and redelivery after a timeout.
- A 60-second command validity window and session-bound Stop/Restart commands to prevent stale actions after client restarts.
- Persistent client messages and visible command replies; message text never triggers actions automatically.
- Local application profiles with process start and stop controls in the GUI.
- Configurable shutdown: close the main window with a timeout, or terminate the process tree immediately.
- Hold Shift and the local Stop button for five seconds to force-terminate the selected process, with a countdown on the button. Releasing either cancels the countdown.
- Per-profile environment variables and required references to Windows secret variables, without storing the resolved secrets in SQLite.
- Rotated `stdout`/`stderr` logs, persistent process events, and quick access to the logs folder.
- Status/Output tabs for the selected host or service, with the latest 500 output records per entry stored in SQLite. Local processes are captured automatically; connected clients can POST batches to `/api/hosts/{id}/output`.
- Application categories and grouped host and local-service lists.
- Bounded automatic restart after a local process crashes.
- Optional HTTP health checks for local services.
- Search, category filters, and a persistent process-event feed.
- Event filters for the last hour, day, week, or all retained history.
- Sidebar navigation: Overview / Services / Events / Settings. Backup and panel login startup are in Settings.
- Explicit, disabled-by-default Windows login startup settings for the panel and selected services.
- Windows notifications for local process exits and degraded HTTP health checks.
- Event-driven GUI refresh after every heartbeat, plus automatic time-based status updates. No manual refresh button is needed.
- Background database/process snapshots keep refresh work off the input/tray thread. Bursts are coalesced with a 250 ms pause between reads; hidden windows pause GUI refresh while API, output capture, recovery, and health monitoring continue.
- SQLite persistence for the latest host states, metric history, and undelivered commands.

## Run

Portable Windows packages are published in the repository's **Releases** tab. For local packages and automated publication, see [releases/](releases/README.md).

To run from source, install the .NET 10 SDK:

```powershell
dotnet run --project src/ServerPanel.App
```

The application uses the system tray and does not occupy the taskbar. Closing the window hides the panel but leaves its API running. Click the ServerPanel tray icon to show the window again; choose Exit (`Выход`) from its context menu to shut down the panel completely.

Exit removes the tray icon immediately and releases the API/database in the background, with a six-second shutdown deadline. It sends no Stop/Kill commands to managed services. Repeated exit requests share the same shutdown operation.

The API deliberately listens on loopback only. Keep the legacy host API local. Optional remote access exposes only documented versioned account/panel routes behind HTTPS/VPN; see [accounts](docs/accounts.md). The legacy API also rejects requests whose `Host` header is not `localhost`, `127.0.0.1` or `[::1]`, so a web page cannot reach it through DNS rebinding. Connect hosts by one of those names.

By default, data is stored in `%LOCALAPPDATA%\ServerPanel\serverpanel.db`. Heartbeat history and delivered command history are retained for 30 days. The latest snapshot of each host remains until explicit removal through a future administrative feature.

Output from managed local processes is written to `%LOCALAPPDATA%\ServerPanel\logs\<profile-id>\stdout.log` and `stderr.log`, or next to the overridden database location. Each log file is limited to 5 MB and has up to three rotated archives. Start, stop, exit, and configuration-change events are stored in SQLite for the configured retention period and displayed in the service card.

The sidebar shows the API status. Startup and bind errors are written to `serverpanel.log` next to the database, so an occupied or Windows-restricted port does not fail silently.

### Configuration

| Environment variable | Default | Purpose |
|---|---|---|
| `SERVERPANEL_DATABASE_PATH` | `%LOCALAPPDATA%\ServerPanel\serverpanel.db` | SQLite file path |
| `SERVERPANEL_API_PORT` | `5088` | Loopback API port; `0` selects an available port for diagnostics |
| `SERVERPANEL_RETENTION_DAYS` | `30` | History retention, from 1 to 3650 days |

## Connect a host

A host sends a heartbeat every 5–10 seconds:

```http
POST http://127.0.0.1:5088/api/hosts/public-web/heartbeat
Content-Type: application/json

{
  "name": "Public website",
  "environment": "Production",
  "address": "https://example.test",
  "cpuPercent": 27.4,
  "memoryMb": 642,
  "requestsPerMinute": 1280,
  "errorRatePercent": 0.18,
  "uptimeSeconds": 86400,
  "version": "1.4.2",
  "health": "Healthy",
  "category": "Sites"
}
```

It then leases queued commands. A command has a stable `id` and a temporary `leaseToken`; the host acknowledges the result through ACK. If no acknowledgement arrives within 30 seconds, the panel makes the command available again. Delivery is therefore at-least-once: the handler must be idempotent by command `id`.

```http
GET http://127.0.0.1:5088/api/hosts/public-web/commands
```

Example background-client loop for ASP.NET Core:

```csharp
using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:5088") };
var sessionId = Guid.NewGuid().ToString("N"); // once per client process startup

while (!stoppingToken.IsCancellationRequested)
{
    await http.PostAsJsonAsync("/api/hosts/public-web/heartbeat", new
    {
        name = "Public website",
        environment = "Production",
        address = "https://example.test",
        cpuPercent = 24.1,
        memoryMb = 612,
        requestsPerMinute = 1200,
        errorRatePercent = 0.12,
        uptimeSeconds = (long)TimeSpan.FromMilliseconds(Environment.TickCount64).TotalSeconds,
        version = "1.4.2",
        health = "Healthy",
        category = "Sites",
        sessionId
    }, stoppingToken);

    var commands = await http.GetFromJsonAsync<HostCommand[]>(
        $"/api/hosts/public-web/commands?sessionId={sessionId}", stoppingToken) ?? [];
    foreach (var command in commands)
    {
        if (command.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
            command.TargetSessionId is not null && command.TargetSessionId != sessionId)
            continue;
        var succeeded = false;
        string? result;
        try
        {
            await HandleCommandAsync(command, stoppingToken); // allowlist + idempotency by Id
            succeeded = true;
            result = "completed";
        }
        catch (Exception exception)
        {
            result = exception.GetType().Name;
        }

        using var ack = await http.PostAsJsonAsync(
            $"/api/hosts/public-web/commands/{command.Id}/ack",
            new { leaseToken = command.LeaseToken, sessionId, succeeded, result }, stoppingToken);
        ack.EnsureSuccessStatusCode();
    }
    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
}

public sealed record HostCommand(string Id, string Action, DateTimeOffset CreatedAtUtc,
    string Status, DateTimeOffset LeaseExpiresAtUtc, string LeaseToken,
    DateTimeOffset ExpiresAtUtc, string? TargetSessionId);
```

`HandleCommandAsync` is host-specific: restrict actions to an allowlist and implement idempotent execution. This loop is an integration example, not a complete standalone application.

Commands can be issued/redelivered only within 60 seconds of enqueueing. An already active lease may still be acknowledged until its lease deadline; this is not an execution timeout. Create a new `sessionId` once per client process startup and include it in heartbeat, command polling, and ACK. Stop/Restart from an earlier session are cancelled. Legacy clients without session IDs remain supported, but only receive TTL protection. On migration to schema v10, old unfinished commands expire immediately rather than being replayed.

### Additional endpoints

| Method | Route | Purpose |
|---|---|---|
| `GET` | `/health` | Panel API health check |
| `GET` | `/api/hosts` | Snapshot of all hosts |
| `GET` | `/api/summary` | Aggregated statistics |
| `GET` | `/api/storage` | Persistent-storage status |
| `POST` | `/api/hosts/{id}/output` | Receive 1–100 output lines (`lines`, plus `sessionId` for session-aware hosts) |
| `GET` | `/api/hosts/{id}/output?limit=500` | Read the bounded latest output tail |
| `POST` | `/api/hosts/{id}/messages` | Receive a client message (`message`, optional GUID `id`) |
| `GET` | `/api/hosts/{id}/messages?limit=100` | Messages from one host |
| `GET` | `/api/messages?limit=100` | Messages from all hosts |
| `GET` | `/api/hosts/{id}/history?limit=120` | Host metric history, up to 1000 samples |
| `POST` | `/api/hosts/{id}/commands` | Enqueue a command |
| `GET` | `/api/hosts/{id}/commands/history?limit=100` | Command status history |
| `POST` | `/api/hosts/{id}/commands/{commandId}/ack` | Acknowledge success or failure for an active lease |

## Verification and operating notes

### Client replies

A registered host can send `{"message":"Players are online. Send Stop again if yes."}` to `/api/hosts/{id}/messages`. Messages are plain text, limited to 2000 characters. An optional 32-character GUID `id` lets the client retry without duplicates. The existing ACK `result` is also displayed as a reply when the lease is valid.

Messages appear immediately in the host card, Events, and the sidebar. They persist in SQLite and backups for the configured retention period. The client owns the meaning of a reply and any confirmation logic: the panel does not execute or requeue commands based on message text. A second manual Stop creates a new command. Do not include credentials or personal data in messages. Schema v9 migrates existing command results, with a backup before migration.

```powershell
dotnet build ServerPanel.slnx -c Debug
dotnet test ServerPanel.slnx -c Debug --no-build
```

Local launch profiles store the executable path, arguments, working directory, category, and recovery policy in SQLite. When automatic restart is enabled, the panel makes a bounded number of attempts with increasing delays. A manual stop never triggers recovery.

Managed processes continue running after the panel exits. On its next launch, ServerPanel reattaches to a saved PID only when the executable path and process start time match. It does not search for unrelated processes by name. Windows login startup is configured separately for the panel and each profile.

**The SQLite file is not encrypted.** Do not send secrets, tokens, or personal data in heartbeats. Ordinary profile environment values are stored in plain text; use secret-variable references for credentials. A child application can still print secrets to its own captured logs.

The **Back up data** button creates a verified SQLite backup while the panel is running. The `--backup` and `--restore` options are also available; restore writes to a new file.

### Detailed guides

The detailed guides below are currently in Russian:

- [Host integration](docs/инструкции/подключение-хоста.md)
- [Status/Output tabs and latest logs](docs/инструкции/вывод-и-логи.md)
- [Client messages and command replies](docs/инструкции/сообщения-клиентов.md)
- [Command validity and client sessions](docs/инструкции/срок-и-сеансы-команд.md)
- [Local service shutdown and Shift-hold force stop](docs/инструкции/остановка-локальных-сервисов.md)
- [Environment variables and secret references](docs/инструкции/переменные-окружения.md)
- [Event period filter](docs/инструкции/фильтр-событий.md)
- [Windows login startup](docs/инструкции/автозапуск-при-входе.md)
- [Backup and restore](docs/инструкции/резервирование-и-восстановление.md)
- [Development roadmap](docs/планы/развитие.md)

## License

ServerPanel is distributed under the [BSD 3-Clause License](LICENSE). Every release archive (panel, relay and security tool) includes the `LICENSE` file.

## Documentation languages

`README.md` is the default English entry point; `README.ru.md` is the Russian version. Update both when features, configuration, or API examples change, and include both in release packages.
