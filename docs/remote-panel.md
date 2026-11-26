# Web and Android preparation

[Русский](remote-panel.ru.md)

**Public access from 1.20.0:** enable [invitation-only device-key accounts](accounts.md), session revocation and signed confirmation. Shared-key settings below describe legacy mode; they cannot bypass account-enabled routes.

Optional **1.19.0 remote control** adds a separate operator key, durable request IDs and typed Start/Stop/Restart for local profiles and connected hosts. See [control setup and retry semantics](remote-control.md). The reader configuration below remains read-only by default.

## Delivered foundation

The Windows panel remains the owner of the processes and SQLite database. `ServerPanel.Connection` is a separate .NET 10 library without Avalonia/Windows dependencies. It contains the versioned JSON types, an endpoint profile and a read-only fallback client suitable for a future .NET Android client or web backend. A JavaScript/Kotlin client can implement the same HTTP contract. Neither a website nor an APK is built in this change.

Both deployment modes are optional:

| Route | Address | Infrastructure |
| --- | --- | --- |
| Direct | HTTPS domain or literal IPv4/IPv6 | TLS reverse proxy on the panel machine or trusted gateway; routed inbound connectivity |
| VPN | HTTPS private domain/IP; explicitly permitted private-IP HTTP for native clients | An already connected OS VPN and a proxy/gateway route to the panel |
| Relay | HTTPS domain/IP of a trusted intermediary | Optional standalone relay and outbound snapshot connector for NAT traversal; [setup](relay.md) |

Route labels describe the endpoint's purpose. The reader performs HTTP requests; it does not install/connect a VPN. The optional [relay service and outbound connector](relay.md) now implement the same read contract through pushed snapshots. Arbitrary paths of the local API are never forwarded.

The listener remains loopback on the existing configured port (default 5088). No public listener, firewall rule, DNS, VPN, external server or new permanent port is created. The legacy host-agent API remains local and unchanged.

## Enable read access

Set these environment variables for the Windows account that starts the panel, then restart it. They also apply to login/update launches; they are not copied into the database, command-line arguments or update plan.

| Variable | Meaning |
| --- | --- |
| `SERVERPANEL_INSTANCE_ID` | A fixed non-empty UUID for this installation. Generate once and retain across updates and all connection routes. |
| `SERVERPANEL_REMOTE_READ_TOKEN` | A secret, cryptographically random base64url token, at least 32 random bytes (43 characters), at most 512 characters. Absence disables the new API. |
| `SERVERPANEL_WEB_ORIGINS` | Optional exact HTTPS origins separated by `;`, without trailing slash. No wildcards. Empty means no cross-origin browser access. |

Generate a token with a password manager or `RandomNumberGenerator.GetBytes(32)` encoded as unpadded base64url. Generate the identity with `Guid.NewGuid()`. Do not use the identity as a password. Distribute the read token separately from the connection profile. Rotate/revoke it by replacing/removing the environment variable and restarting the panel. This first stage has one reader credential, no user accounts, device enrollment or per-device revocation.

The token grants all snapshot reading. It is deliberately unable to submit remote control commands. Names/categories/metrics are still private data; assign neutral display names if they contain secrets. Snapshot timestamps describe collection time, not a transaction spanning all processes.

## HTTP contract v1

The reading routes below require `Authorization: Bearer <reader-or-operator-token>`. Tokens in query strings and cookies are not supported. Responses use JSON camelCase and `Cache-Control: no-store`. No streaming/caching is advertised; the separate optional command contract requires the operator key.

| Method / path | Response |
| --- | --- |
| `GET /api/v1/panel/info` | `{ protocolVersion: 1, instanceId: UUID, version: string, capabilities: ["snapshot"] }` |
| `GET /api/v1/panel/snapshot` | `{ instanceId: UUID, capturedAtUtc: ISO8601, hosts: [...], services: [...] }` |

Host fields: `id`, `name`, `category`, `health`, `lastSeenUtc`, `cpuPercent`, `memoryMb`, `requestsPerMinute`, `errorRatePercent`, `uptimeSeconds`. Service fields: `id`, `name`, `category`, `isRunning`. With control enabled, rows additionally expose `runtimeId`, and info/snapshot expose `controlSessionId`; these are preconditions, not credentials. Launch paths/arguments, environment variables, internal host addresses, command lease tokens and log contents are excluded. Clients derive connectivity from `lastSeenUtc`. Authenticated replies also have `X-ServerPanel-Instance`.

Disabled API: 404. Missing/invalid token: 401. Disallowed browser origin: 403. Unsupported write method: 405. CORS permits GET and the Authorization header only for configured origins; CORS is not authentication. Same-origin deployments need no additional allowed origin, while cross-origin browser clients must use `credentials: "omit"` and handle preflight. Do not put the reader token in bundled website source or URL; keep it in memory for the session. Android should store it in OS-protected credential storage.

## Endpoint profile and failover

See [connection-profile.example.json](connection-profile.example.json). It contains only public connection metadata; supply the token separately. In .NET deserialize with `new JsonSerializerOptions(JsonSerializerDefaults.Web)` and create `PanelConnectionClient(profile, () => token)`. Call `GetSnapshotAsync(cancellationToken)` on a single reusable instance. The client owns/disposes its HTTP handler; a custom handler used by a production application must also disable redirects and retain normal certificate validation.

- Configure 1–8 distinct origins (no path, userinfo, query or fragment), in priority order. All must be trusted addresses belonging to the same installation.
- Each attempt probes authenticated `info`, checks protocol/capability/expected instance UUID, then reads and verifies `snapshot`. The last successful route becomes preferred in memory; a fresh client restores configured order. Primary recovery is tried when the preferred route fails, not by background probes.
- Default budget is three seconds for both requests together per endpoint, up to 24 seconds for eight endpoints. Poll sequentially, never overlap polling; use a visible reconnect state and a delay/backoff between cycles. Caller cancellation stops the whole cycle.
- Network errors, per-route timeout, 408 and 5xx advance to the next address. 401/403/429, redirects, invalid JSON, wrong identity or unsupported protocol stop immediately. Do not silently work with a different panel or retry a credential across unrelated discovered hosts.
- Read results only are retried. Future Stop/Restart/console requests must have durable request IDs, expected target session, expiry and status lookup before any replay. Connection loss after sending a write is an unknown result, not proof that it failed.
- HTTPS always uses normal certificate validation. Literal public IPs need a certificate valid for that IP; an IP fallback does not justify skipping TLS checks. Explicit `allowPrivateHttp: true` is accepted only for loopback, RFC1918 or IPv6 ULA literals (and localhost), regardless of route label. It is intended for a separately protected VPN/private path, never public cleartext. No automatic HTTPS-to-HTTP downgrade.
- A browser loaded over HTTPS cannot generally fetch HTTP VPN endpoints (mixed content); browser/local-network policy may further restrict private network requests. Prefer HTTPS or a same-origin relay. Android network security configuration must permit any deliberately chosen private HTTP exception; do not globally disable cleartext protection.
- API fallbacks do not make the website itself available when its hosting domain fails. The future site needs independent static hosting/PWA caching and a way to open its alternate domains; Android can retain the profile offline.

## Proxy and relay boundary

Publish **only** the exact `/api/v1/panel/info` and `/api/v1/panel/snapshot` paths (GET/OPTIONS); deny every other upstream path. Forward Authorization and Origin, preserve JSON/status codes, disable caching and request-body logging, apply connection/rate limits and terminate valid TLS. The local `/api/hosts`, `/api/storage`, command polling/ACK and all legacy endpoints have no remote authentication and must never be reachable through a broad proxy rule. Keep loopback connectivity confined to a trusted gateway. This repository does not deploy that gateway.

The optional relay uses separate outbound agent and reader keys, binds its publisher to one installation UUID, and serves only this projection. The panel publishes over outbound HTTPS with session fencing, sequence checks and reconnect backoff; stale snapshots become 503 after 30 seconds. See [relay deployment, keys and failure semantics](relay.md). Neither key belongs in the connection profile; no central account system is assumed.

## Next implementation gates

1. Operator-key control with durable IDs/audit records is implemented; per-user identities and sanitized log reads with cursors remain future work. For enabled control add only the documented [command paths](remote-control.md) to the proxy allowlist.
2. Optional relay + outbound connector are implemented for read snapshots; real production network deployment remains to be verified.
3. Website and Android clients sharing profile semantics, offline/reconnect UX, credential storage and optional VPN routing. Do not automatically run both direct and relay writes.
4. Real multi-domain/IP/VPN/NAT/TLS tests and Android/browser verification before declaring remote deployment ready. Current tests include real loopback relay publishing/reading and standalone package smoke checks, not external infrastructure.

Platform guidance: [ASP.NET Core CORS](https://learn.microsoft.com/aspnet/core/security/cors), [Android network security configuration](https://developer.android.com/privacy-and-security/security-config), [Android cleartext risks](https://developer.android.com/privacy-and-security/risks/cleartext-communications).
