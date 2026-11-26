# Optional snapshot relay

[Русский](relay.ru.md)

**Accounts in 1.20.0:** follow [account-mode setup](accounts.md) for public access. It adds the pinned panel issuer, invitations and signed commands; shared reader/operator keys below apply only to legacy mode. The agent transport key remains separate and required.

From **1.19.0**, an optional distinct operator key and persistent command journal also enable typed remote control of local profiles/connected hosts. [Configuration, API and at-most-once semantics](remote-control.md). Without that configuration the relay remains read-only.

The standalone .NET 10 relay runs on Windows or Linux. The Windows panel sends sanitized snapshots **outbound** over HTTPS every five seconds. Readers use the existing `/api/v1/panel/info` and `/api/v1/panel/snapshot` contract and the same installation UUID as for direct access. This supports NAT access without an inbound port on the panel machine. Optional control exchanges use the same outbound connection direction; no generic HTTP proxy or remote shell is exposed.

```text
Windows panel --outbound HTTPS POST--> Relay <--HTTPS GET-- Website / Android
       |                                  |
       +-- optional direct/VPN route -----+---- same instanceId
```

## Start the standalone server

Use `ServerPanel-Relay-<version>-win-x64/ServerPanel.Relay.exe` on Windows. On Linux extract `ServerPanel-Relay-<version>-linux-x64.zip`, run `chmod +x ServerPanel.Relay`, then `./ServerPanel.Relay`. These are self-contained packages. For source development: `dotnet run --project src/ServerPanel.Relay`. Configure the following **before** starting:

| Relay variable | Required value |
| --- | --- |
| `SERVERPANEL_RELAY_INSTANCE_ID` | The panel's permanent installation UUID |
| `SERVERPANEL_RELAY_AGENT_TOKEN` | A random base64url agent key, 43–512 characters |
| `SERVERPANEL_RELAY_READ_TOKEN` | A **different** random base64url reader key, 43–512 characters |
| `SERVERPANEL_RELAY_LISTEN_URL` | One explicitly allocated IP origin, e.g. `http://127.0.0.1:<allocated-port>` behind a TLS reverse proxy |
| `SERVERPANEL_RELAY_WEB_ORIGINS` | Optional exact HTTPS website origins, separated by `;`, without trailing slash |
| `SERVERPANEL_RELAY_ALLOW_NETWORK_HTTP` | Optional `true` only for an explicitly trusted proxy/container network when listening on a non-loopback HTTP address |

Generate independent keys from at least 32 cryptographically random bytes (unpadded base64url). No real key belongs in Git, a URL, a browser bundle, a connection profile, command-line arguments or proxy logs. Store environment credentials in your deployment's protected secret configuration. Both keys are mandatory; equal keys and empty UUIDs are rejected.

There is **no default listener port**. Allocate/check a permanent port against your global registry before deployment. The relay refuses missing/invalid configuration. Loopback HTTP is the default permitted HTTP scope; `https://<IP>:<allocated-port>` can use normal ASP.NET Core/Kestrel certificate configuration. TLS certificates are not provisioned by the application. Non-loopback HTTP requires explicit opt-in and must be isolated behind TLS; never expose that cleartext listener to the public Internet. No firewall, domain, VPN, system service or public deployment is created automatically.

One relay process represents **one panel installation**. Multiple reader devices are supported; this is not a multi-tenant account service. Run separate configured instances for separate panels. A load balancer must keep all agent/reader requests for one relay on the same stateful process. This first implementation has no distributed/shared state.

## Enable the panel's outgoing connector

Set the following in the environment of the Windows account that launches ServerPanel, then restart the panel:

| Panel variable | Value |
| --- | --- |
| `SERVERPANEL_INSTANCE_ID` | Same permanent UUID as on the relay and in every reader profile |
| `SERVERPANEL_RELAY_URLS` | One or more trusted HTTPS relay origins separated by `;`, maximum eight |
| `SERVERPANEL_RELAY_AGENT_TOKEN` | The relay's agent key |
| `SERVERPANEL_RELAY_ALLOW_PRIVATE_HTTP` | Optional `true` for explicitly trusted private-IP/loopback HTTP during local/VPN use |

Absence of `SERVERPANEL_RELAY_URLS` disables publishing. The direct read API has its own `SERVERPANEL_REMOTE_READ_TOKEN`; it is **not required** to enable relay publishing. Thus direct-only, relay-only and combined operation are possible. Never reuse the agent key as a direct reader key.

Each configured relay origin has its own independent worker/session and receives snapshots. Use multiple origins for **independent relay servers**, not aliases of the same server: two active publisher sessions to one server conflict. All replicas must be configured with the same UUID and agent key; their reader key should match the one supplied to a fallback client. Aliases of a single relay belong in the reader's endpoint profile instead.

The sidebar shows `Relay disabled` or the ordered connector states: `Connecting`, `Online`, `Unavailable`, `Conflict`, `Rejected`, `Stopped`. `Online` means the last update was acknowledged, not that a public browser/Android deployment was verified. A busy registration yields `Conflict` and retries with backoff without overwriting the live session. Auth failure, wrong identity, sequence conflict, invalid payload or redirect yields `Rejected` and stops that worker until panel restart/configuration correction. The other relay workers and local services continue independently.

Requests have an eight-second budget; regular updates are five seconds apart after acknowledgement. Temporary network errors, 408, 429 and 5xx reconnect with exponential backoff (about 1–15 seconds plus jitter). Normal TLS checks stay enabled and redirects are refused. Cancellation aborts HTTP requests; panel shutdown cancels publishers before disposing the database. Capture callbacks must honor cancellation; readers never cause local HTTP calls or local API forwarding.

## Reader/proxy configuration

In the [connection profile](connection-profile.example.json) add the relay HTTPS origin with `route: "Relay"` and the same UUID. Supply its reader key separately. For fallback across direct and relay routes, configure the same reader key on those routes, or provide an appropriate endpoint-aware credential layer in a future client. The present `PanelConnectionClient` uses one reader credential per profile.

The relay has no API for file access, service configuration, legacy heartbeat/ACK or log scraping. Unknown paths return 404. The default reader/publisher allowlist is:

- `POST /api/v1/relay/session`, `/api/v1/relay/snapshots` and `/api/v1/relay/disconnect` for the authenticated outbound agent;
- `GET/OPTIONS /api/v1/panel/info` and `/api/v1/panel/snapshot` for readers.

Preserve Authorization, Origin and HTTP status codes through your proxy; disable caching/body/credential logging and redirects. Add perimeter authentication-traffic limits and TLS. The relay applies separate authenticated fixed-window budgets (60 agent requests/minute; 600 reader requests/minute, shared across readers), a 128-connection limit, and a 2 MiB request limit. These are safeguards, not a replacement for perimeter denial-of-service protection. Same-origin and CORS browser rules match the [direct read API](remote-panel.md); public HTTPS and literal-IP certificates must validate normally.

## State and failure semantics

Agent protocol v1 uses the agent Bearer key and JSON:

1. `POST /api/v1/relay/session`: `{ instanceId, sessionId }`, with a random UUID per connector lifetime. Registration is idempotent for that session. A different live session gets 409.
2. `POST /api/v1/relay/snapshots`: `{ instanceId, sessionId, sequence, info, snapshot }`. Sequence is positive and increases per worker. UUIDs/protocol/capabilities must match; only sanitized v1 DTOs are serialized. Maximum 5000 hosts/services, bounded text fields and finite nonnegative metrics apply. Invalid/oversized payloads are rejected, never cached.
3. `POST /api/v1/relay/disconnect`: `{ instanceId, sessionId }` releases only the matching session and clears its snapshot. Normal panel exit makes a best-effort release with a separate two-second deadline; a different session cannot release the active publisher.
4. Successful registration/update/release: 204. Missing/invalid or wrong-scope key: 401. Invalid identity/payload: 400. Sequence/live-session conflict: 409. Lost/expired registration: 410, causing re-registration with backoff. Unknown fields cannot add arbitrary proxy behavior or configuration to reader output.

Exact duplicate updates are acknowledged but **do not extend freshness**; changed duplicates and older sequences get 409. Lost acknowledgements may skip a sequence: the next attempt captures current state rather than replaying a stale pending packet. The relay retains one detached snapshot in memory. There is no credential/snapshot persistence, disk queue or old-packet replay after restart.

Freshness is measured by the relay's receipt clock, not the panel's wall clock. After **30 seconds without a new accepted sequence**, both reader routes return **503** rather than serving stale data. A graceful disconnect clears it immediately. The existing fallback client can then try direct/VPN/another relay. A replacement publisher can take over after the previous session has not registered or published for 30 seconds; old sessions cannot overwrite a new live session. A fast restart after a crash waits/retries registration until the lease expires. Stop/restart of a relay loses its in-memory state: readers get 503 until the panel reconnects and publishes again. In-memory UUIDs do not replace token/TLS authentication.

## Validation and boundaries

Tests cover actual local HTTP publishing/reading, key separation, CORS, wrong UUID, duplicates/order, freshness, session takeover, reconnection after lost ACK/restart, request limits, shutdown cancellation and stale-relay fallback to a real direct API. Windows and Linux packages are smoke-tested as standalone processes on OS-assigned temporary loopback ports in CI.

No live domain, production NAT/VPN, TLS proxy, Android app or browser UI deployment is claimed by these tests. Remote control is optional and separately documented; logs and website/APK remain future stages. Add only the exact command/exchange routes from [remote control](remote-control.md) when enabling it.
