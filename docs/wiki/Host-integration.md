# Connect an application

[Русский](Host-integration-RU.md) · [Home](Home.md)

A connected host reports state and executes its own allowlisted commands. It can be a bot, website, dedicated game server or bridge. Use a unique stable host ID for each simultaneously running instance.

## 1. Heartbeat

Generate a GUID-N session once per client process startup and reuse it until that process ends. Send heartbeat every 5–10 seconds.

```http
POST http://127.0.0.1:5088/api/hosts/my-bot/heartbeat
Content-Type: application/json

{
  "name": "My bot",
  "category": "Bots",
  "environment": "Production",
  "sessionId": "0123456789abcdef0123456789abcdef",
  "cpuPercent": 2.5,
  "memoryMb": 64,
  "requestsPerMinute": 12,
  "errorRatePercent": 0,
  "uptimeSeconds": 120,
  "version": "1.0.0",
  "health": "Healthy"
}
```

`name` is required. Keep supplying sessionId once enabled. Replace the example session with the actual process session; it is not an authentication credential.

ONLINE is a heartbeat age up to 15 seconds, STALE up to 45, then OFFLINE. The application decides its own health text. [Parent links and branch readiness](../host-hierarchy.md) are separate.

## 2. Poll, execute and acknowledge

```text
GET /api/hosts/my-bot/commands?sessionId=<current GUID-N>
```

A leased command includes `id`, `action`, `leaseToken`, `expiresAtUtc`, `leaseExpiresAtUtc` and optional `targetSessionId`. Before starting any action, verify expiry and target session and deduplicate the stable command ID. Dispatch only supported actions.

```http
POST /api/hosts/my-bot/commands/<command-id>/ack
Content-Type: application/json

{
  "leaseToken": "<token from this lease>",
  "sessionId": "<current GUID-N>",
  "succeeded": true,
  "result": "Operation completed"
}
```

Successful ACK returns 204; a stale/wrong lease or session returns 409. Default validity is 60 seconds, lease 30 seconds. Local delivery is at least once; retries can occur while valid. Stop/Restart bind to the registered session. Start has TTL but is not session-bound; all branch actions and console input are session-bound. A new client session cancels stale bound actions.

Never turn an unknown action or output line into a shell command. An ACK reports the client's stated outcome. [Full session/TTL rules](../инструкции/срок-и-сеансы-команд.md) · [Remote deduplication differs](../remote-control.md#reconnect-and-execution-semantics).

## 3. Send messages and output

A client can decline Stop and explain that players are online using `succeeded:false` and `result`. Confirmation and a second Stop are client behavior; the panel does not interpret message text.

Independent message:

```http
POST /api/hosts/my-bot/messages
Content-Type: application/json

{"id":"abcdef0123456789abcdef0123456789","message":"Players are online. Send Stop again to confirm."}
```

The optional GUID-N message ID deduplicates retries with identical content. Different content with the same ID returns 409. Message length is 1–2000 characters, without NUL.

Output uses a separate endpoint after registration:

```http
POST /api/hosts/my-bot/output
Content-Type: application/json

{"sessionId":"0123456789abcdef0123456789abcdef","lines":[{"stream":"stdout","text":"Server started"},{"stream":"log","text":"[Bridge] ready"}]}
```

Send 1–100 separate lines, streams stdout/stderr/log. The batch is atomic and returns 204. Output batches do not deduplicate: resending adds records again. Keep queues bounded and avoid blocking the application's main work on monitoring. SQLite keeps the latest 500 original records per entry.

For explicit input advertise `supportsConsoleInput:true`, receive action `console` and handle its `input` through your client. Echo input yourself if it should appear in logs.

[Console protocol](../инструкции/консольный-ввод.md) · [Output reference](../инструкции/вывод-и-логи.md) · [Message reference](../инструкции/сообщения-клиентов.md) · [Host trees/MIE](../host-hierarchy.md)

The legacy API is loopback-only without separate authentication. Logs/messages are stored in plain text; avoid secrets. External access uses optional [account/remote routes](../accounts.md), not exposing the host API.
