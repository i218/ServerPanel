# Host trees and colored output (1.22.0)

[Русский](инструкции/дерево-хостов-и-консоль.md)

## Heartbeat contract

The existing loopback host API accepts two optional fields. Existing clients remain flat and do not gain branch controls automatically.

```http
POST http://127.0.0.1:5088/api/hosts/network/heartbeat
Content-Type: application/json

{"name":"Network controller","category":"Game servers","health":"Healthy","sessionId":"0123456789abcdef0123456789abcdef","supportsBranchControl":true}
```

```http
POST http://127.0.0.1:5088/api/hosts/network-proxy/heartbeat
Content-Type: application/json

{"name":"Proxy","category":"Proxy","parentId":"network","health":"Healthy","sessionId":"abcdef0123456789abcdef0123456789"}
```

- `parentId`: exact host ID, optional/null for a root; whitespace is trimmed, maximum 128 printable characters. IDs and cycle checks are case-insensitive. A heartbeat omitting this field detaches that host.
- Children may register before their parent. They remain visible with a missing-link warning. Self-parenting and cycles return 400, including cycles completed by a later heartbeat.
- Any node can have children and can explicitly advertise `supportsBranchControl`. This requires a GUID-N `sessionId`, generated once per controller process startup. Do not generate it on each heartbeat.
- Root categories group the complete branch; each host's original category remains in its snapshot. Search retains ancestors and shows matching branches. The arrow collapses descendants; a hidden selection moves to its nearest visible ancestor.
- Own CPU, health and uptime stay separate from the number of ready descendants. Ready means heartbeat within 15 seconds, no lost ancestor, and health not starting with Stopped/Stopping/Starting/Failed/Unhealthy/Offline. A parent older than 45 seconds, or missing, marks its descendants as having no link even if their own heartbeats are fresh. STALE begins after 15 seconds. This is an availability projection, not proof that a game accepts players.
- Hierarchy supports multiple nesting levels. Collapse state is local to the open panel and does not change the client's services or permissions.

## Explicit branch commands

The normal Start/Restart/Stop buttons still target only the selected host. A controller advertising support gets separate **Start branch / Restart branch / Stop branch** buttons.

Actions are `start-tree`, `restart-tree`, `stop-tree`. They go to **one queue: the selected controller's queue**. The panel never sends a copy to each descendant. The controller owns ordering, dependencies, confirmations, partial failure and rollback.

```http
POST http://127.0.0.1:5088/api/hosts/network/commands
Content-Type: application/json

{"action":"restart-tree"}
```

The controller needs a heartbeat within 30 seconds, a current session and no unavailable ancestor. All three actions, including Start branch, bind to that session and expire after 60 seconds. Poll and ACK as documented in [the connection guide](инструкции/подключение-хоста.md):

```text
GET /api/hosts/network/commands?sessionId=<current GUID-N>
POST /api/hosts/network/commands/<id>/ack
{"leaseToken":"<current token>","sessionId":"<current GUID-N>","succeeded":true,"result":"Branch operation completed"}
```

Validate deadline/session before side effects and deduplicate by stable command ID. A local lease is 30 seconds and ordinary queue delivery may repeat. A changed process session cancels old branch commands. Capability/freshness is checked again before delivery. Do not ACK completion before the operation has actually completed; if the client ACKs only acceptance, say so in `result`, then report progress/final outcome through messages and heartbeat. An ACK is the client's statement, not independent panel verification. Clients must not auto-repeat an operation after an uncertain outcome.

Direct and relay control use the same actions with `targetKind:"host"`, controller ID and current `expectedRuntimeId:"session:<GUID-N>"`. Existing request signing, roles, expiry, durable request-ID deduplication and host ACK apply. Branch actions are not accepted for local service profiles. A read snapshot and parent relationship do not grant control rights.

## Signed snapshots and storage

The connection library adds `PanelHost.ParentId` and `SupportsBranchControl`. Upgrade panel, relay and consuming SDK together before enabling hierarchy in account mode. Flat snapshots keep the original v1 signature representation. Hierarchical snapshots (any non-null parent or branch capability) use domain `ServerPanel/snapshot/v2`: keep all original header and host fields, then append each host's ParentId and capability (`1`/`0`) in host-array order, before service count and service fields. Fields retain the existing four-byte big-endian UTF-8 length encoding, null as empty. Use `AccountCrypto` rather than reimplementing serialization. Removing or changing graph metadata invalidates the signature; no unsigned fallback is introduced.

The main SQLite schema becomes **15** with a pre-migration backup. Parent relationships and capability survive panel restart; freshness/session checks still gate commands. Do not open the upgraded DB with an older binary. Full backups must also include security settings and account/control sidecars as described in [accounts](accounts.md).

## Console presentation

Formatted output supports ANSI 16/256/truecolor, bold/reset, Minecraft § colors and hex colors. Terminal cursor, title and hyperlink sequences are ignored. Text/HTML stays literal. A source/plugin prefix appears when it changes; hidden repeated prefixes reserve their width, preserving banners and indentation. Paper-style `[HH:mm:ss WARN]:` and thread/logger prefixes are recognized.

The filters **All output / Server / Application / Commands** operate on retained original records. stdout/stderr default to Server, log to Application, `[MIE]` to Application, and a cleaned line starting `> ` to Commands. These are presentation heuristics; clients should echo their own commands if they want them here. Sending stdin does not automatically add a log record.

Consecutive duplicates match content, stream, severity **and style**, ignoring timestamp wrappers. The UI shows time range and count; storage/API retain up to 500 original records. Raw view is a selectable plain-text transport view with control/color codes removed; the original escape codes remain in SQLite and output API.

Opening another host/service/session starts at the latest output with following enabled. Scrolling upward, Home/PageUp or returning to a bookmark pauses following; clicking/selecting text, layout refresh and downward scrolling do not. End/Shift+Down resumes it. See [console input and navigation](инструкции/консольный-ввод.md).

## MIE connection checklist

Only ServerPanel is changed in this release. Existing MIE heartbeats stay flat until its bridge is updated.

1. Keep four stable IDs: controller, proxy, lobby, game server. In each game heartbeat set `parentId` to the controller's actual ID (the value returned by its HostId helper), not its display name.
2. Keep each process's existing session. Send ParentId on every child heartbeat, including stopped/starting states.
3. The existing MIE root heartbeat and HandleWebAsync start/stop/restart manage the launcher web service only. **Do not set supportsBranchControl=true until a separate branch handler exists.** A parentId alone already enables the tree safely.
4. Implement the three exact tree actions in the root command loop. The root must orchestrate its own network, e.g. start backends before proxy and stop in reverse order, using its actual dependency model. Keep the normal three actions scoped to the web service.
5. Persist/deduplicate command IDs before side effects; validate root session and deadline; handle confirmation/players online through messages/results. Report partial failures honestly. The panel does not infer completion from child registration.
6. Send original ANSI/Minecraft output unchanged through the existing output batch API. Use stdout/stderr for server output and log for launcher output; existing `[MIE]` and `> ` labels are recognized. No new listener or port is needed.
