# Remote start, stop and restart

[Русский](remote-control.ru.md)

**Account mode 1.20.0:** [invitation-only accounts and signed commands](accounts.md) replace shared reader/operator keys on enabled routes. Shared-key settings below describe legacy mode. Account-mode journals include short-lived session proofs and move into `<main DB>.security/`. The main DB is now schema 14; full backups must preserve all security sidecars.

Available from **1.19.0**, independently opt-in. Works through the loopback direct API behind your HTTPS proxy and through the outbound relay connector. Only existing local profiles and registered hosts can be targeted; no executable paths, shell/console input or settings edits are accepted. The website/APK and production network deployment remain separate work.

## Keys and durable storage

| Component | Additional environment setting |
| --- | --- |
| Panel | `SERVERPANEL_CONTROL_TOKEN`: a random 43–512 character base64url operator key; also enables the local command processor |
| Direct API | Keep `SERVERPANEL_REMOTE_READ_TOKEN` and `SERVERPANEL_INSTANCE_ID`; the operator key must differ from the reader key |
| Relay | `SERVERPANEL_RELAY_CONTROL_TOKEN`: operator key, distinct from both reader and agent keys |
| Relay | `SERVERPANEL_RELAY_CONTROL_DATABASE`: required **absolute persistent path** to its command SQLite journal |

For combined direct/relay fallback use the same operator key on those reader-facing routes; the agent key remains different. The panel can enable relay-only control without enabling its direct read API: it still needs `SERVERPANEL_CONTROL_TOKEN`, the installation UUID and the existing relay publisher settings. Missing operator configuration leaves that component read-only. Update both panel and relay before enabling control. No new listener/port is created.

The panel journal is `<panel database path>.control.db`, e.g. `%LOCALAPPDATA%\ServerPanel\serverpanel.db.control.db`. Every route ultimately executes through **this one journal**. The relay has its own durable admission/result journal; snapshots remain ephemeral. Mount a persistent volume for the relay journal. Never delete/reset these files to clear a command, share one journal between different panel UUIDs, or run several independent executors for the same installation. Two processes must not concurrently recover the same panel journal.

Journals keep immutable request IDs/payloads and state/source/time records, not launch arguments. Account-mode payloads include short-lived session proofs; treat journals as sensitive. They retain tombstones instead of automatically pruning IDs; capacity is 100,000 requests, after which new admissions fail with 429. Review/archive safely before capacity is exhausted; do not reuse IDs. Files are not encrypted and need restricted filesystem permissions.

The main panel database upgrades to **schema 14**, with a pre-upgrade backup. This compatibility marker prevents old binaries reopening a queue containing protected remote commands. The normal panel backup covers the main DB, **not the control/security sidecars**. For a consistent full backup stop the panel/relay, then copy the main DB, security directory, panel control journal and relay control journal together. Restoring an older journal/database or losing the journal invalidates the deduplication evidence: reconcile process/host state manually and use fresh installation/session configuration before new control. Do not downgrade while remote commands are outstanding.

## HTTP contract

The operator Bearer key can read snapshots and command status and submit commands. A reader key cannot submit **or inspect** command records; an agent key only carries relay delivery/results. Browser requests must still match exact configured origins; POST uses `Content-Type: application/json`. No cookie/query authentication.

| Method / path | Meaning |
| --- | --- |
| `POST /api/v1/panel/commands` | Persist one immutable request and return `ControlResult` (202 means admitted, not executed) |
| `GET /api/v1/panel/commands/{requestId}` | Persisted result, even when the relay's snapshot is offline; unknown ID: 404 |

Request fields:

```json
{
  "requestId": "new-UUID-once-per-user-intent",
  "instanceId": "configured-installation-UUID",
  "panelSessionId": "snapshot.controlSessionId",
  "targetKind": "service",
  "serviceId": "selected-profile-or-host-ID",
  "action": "restart",
  "expectedRuntimeId": "selected-row.runtimeId",
  "expiresAtUtc": "UTC-time-no-more-than-60-seconds-ahead"
}
```

This is a shape illustration; UUID/time placeholders must be replaced with valid values. `targetKind` is `service` (local profile, default) or `host` (connected agent). Actions are exactly `start`, `stop`, `restart`. `serviceId` holds the selected target ID for either kind. With control enabled, info advertises `service-control`, info/snapshot expose `controlSessionId`, and target rows expose `runtimeId`. These are preconditions, **not authentication secrets**. Host control requires a fresh heartbeat and a host session ID; sessionless legacy hosts cannot be remotely controlled.

Response: `{ request: <same immutable request>, status, code, updatedAtUtc }`. Codes are sanitized; no raw exception/lease token/secret is returned. Reusing an ID with different fields is 409. Expiry is required and may be at most 60 seconds ahead; the service checks it again before acting under the process lock. A new request against an old panel session is rejected. Relay admission additionally requires a fresh matching snapshot/target; offline new commands get 503. Other admission errors: 400 invalid input, 401 wrong role/key, 429 journal/rate capacity. Already admitted duplicates return the stored state, including after expiry.

## Reconnect and execution semantics

1. Generate **one UUID for one user intent** and preserve the complete request before sending. The same ID/body must survive reconnects and route changes. A genuinely new user action requires a new UUID and a fresh snapshot.
2. The panel commits `Executing` **before** invoking a local process operation. Concurrent direct/relay/replica submissions of the same ID cannot claim it twice. A recorded result is returned on duplicates.
3. Process actions and SQLite are not one atomic transaction. On panel interruption after claim, the durable state becomes **Indeterminate**, never automatically executed again. A partial restart can have stopped a process before failing. Inspect actual state before deciding on a new action.
4. A host request creates one stable `remote-<requestId:N>` command in the existing agent queue. IDs are opaque strings; clients must not assume all IDs are bare GUIDs. It is issued **at most once**, with the existing lease token/ACK format. The issue marker is committed before returning the lease response. Lost delivery/ACK does not trigger redelivery; uncertainty is preferred over a duplicate restart. Ordinary GUI/local API commands keep their original retry policy.
5. Hosts still decide how to implement Start/Stop/Restart. Succeeded for a host means its positive ACK, not independent proof of OS shutdown/restart. Negative ACK is Failed. Once-issued commands without a valid ACK become Indeterminate; a command never issued can expire/reject safely. Old host sessions and a panel with control disabled cannot receive pending one-shot commands.
6. Relay admission and results persist across relay restarts. Its outbound exchange resends unfinalized requests; the panel journal answers duplicates without another side effect. Losing a result upload does not cause a new execution. Pending relay status during an outage is **not evidence of non-execution**; reconcile after reconnect or query another configured route.

Statuses include `Queued`, relay `Dispatched`, `Executing`, direct host `HostQueued`/`HostIssued`, and terminal `Succeeded`, `Failed`, `Rejected`, `Expired`, `Indeterminate`. None of the pending statuses is success. This provides at-most-once execution attempts/host delivery, **not guaranteed exactly-once completion**. Lost disk state, an older backup or a malicious custom agent are outside that guarantee.

## Client use

Use `PanelConnectionClient` with the **operator** credential, call `GetSnapshotAsync`, select the target's ID/runtime and `ControlSessionId`, build the immutable request, then `SubmitControlAsync`. Submission probes the current route's identity/session/capability and performs **one** POST on the last successful read route; it does not silently fail over a write. Its probe/write waits are bounded by the configured attempt timeout.

`ControlDeliveryUncertainException.RequestId` means the POST or its response may have been lost. Call `GetControlStatusAsync(requestId)`: it checks all configured routes and prefers a terminal record over an unfinished replica. `null` means no reachable route knows the ID; it is not proof that an unavailable route did nothing. If retrying delivery is appropriate, send **the identical request/ID**. Never regenerate expiry/session/ID merely to retry a lost response. The API itself deduplicates explicit retries; the SDK avoids blind write replay. Caller cancellation after sending also leaves an uncertain outcome.

## Proxy/agent paths

For direct/relay operator access allow POST `/api/v1/panel/commands`, GET `/api/v1/panel/commands/<UUID>` and corresponding CORS OPTIONS, in addition to info/snapshot. Never broadly expose `/api/hosts` or the legacy local API. The relay agent additionally needs POST `/api/v1/relay/control` with `{ instanceId, sessionId, results: [...] }`; its response contains up to 16 immutable `requests`. Existing relay session fencing, TLS and agent authentication apply. The connector bounds in-memory outstanding reports and redelivers only to the persistent local journal.

Tests cover concurrent durable admission, crash-state recovery, stale runtime/session/expiry, real managed-process Start/Restart/Stop, one-shot host leasing/ACK in memory and SQLite, direct/relay authentication, actual outbound control exchange, relay restart/lost response reconciliation, and SDK no-write-failover. Standalone Windows/Linux relay smoke checks exercise operator admission/result exchange. These do not prove real production network or game-server behavior.
