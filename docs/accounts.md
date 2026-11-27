# Accounts, sessions and signed commands

[Русский](accounts.ru.md)

Available from **1.20.0**, explicitly opt-in for one panel installation. Update the panel, every relay and clients together. This is the account/API foundation and a working Windows/Linux command-line client; a website, Android UI and public deployment are separate stages.

## Desktop management (from 1.21.0)

Open **Settings → Accounts and remote access**. The separate SecurityTool is optional for desktop administration.

1. Expand **Connection and security settings**. Enable invitation-only accounts. Keep the existing installation UUID; a new installation receives a draft UUID automatically.
2. Paste an existing owner device public key, or enter/repeat a password (12+ characters) and choose **Create and save encrypted owner key…**. Save to a new file in a private directory and back it up separately. Existing key files are never overwritten.
3. Configure the direct account API, exact website origins and optional outbound relay origins/agent secret. Generate/copy an agent secret here if needed, then configure the same secret and the panel issuer pin on each relay. No listener port or relay server configuration is changed automatically.
4. Set pre-authentication limits and session/invitation lifetimes, then **Save connection and security settings**. Exit the panel through its tray menu and start it again. Connection/security settings apply on the next start; account administration below takes effect immediately. The enrolled UUID/owner key cannot be changed or accounts disabled from this form.
5. **Accounts:** select a user, edit its name/role/disabled state and save, or revoke all its sessions. Owner identity is fixed. Role changes/disabling revoke sessions; re-enabling requires a fresh login.
6. **Invitations:** paste the intended device's P-256 public key, choose name/role, create and copy its one-time token. The token is shown only until leaving Settings/hiding the window. Select an invitation to cancel it. The list distinguishes active vs used/cancelled invitations; no plaintext tokens are stored in the list.
7. **Sessions:** select/revoke a session. **Audit:** view the latest 100 events with user identity, readable age, target and outcome. Lists update every five seconds while Settings is visible; active sessions/invitations appear first.

Local GUI administration trusts the current Windows user, who already controls the panel's local processes/data. It does not require a remote device key and has no new HTTP/relay route; audit explicitly marks it `local-gui`. Protect the Windows session accordingly. Remote clients still require the existing invitation, device signatures and valid sessions.

GUI preferences are stored in **`<main DB>.security-settings/remote.dpapi`**, encrypted with DPAPI CurrentUser in a restricted directory. On startup saved GUI values override the corresponding process environment variables; untouched installations retain their previous environment configuration. Corrupt/unreadable preferences fail closed instead of silently enabling legacy access. For recovery restore the protected settings and original Windows profile from a full backup. Copying only the main DB or normal update backup does not include these preferences, account state or issuer keys.

Defaults remain 600 requests/IP/minute, 6000 total/minute, 15-minute sessions and 24-hour invitations. GUI bounds: 10–60000 requests/IP/minute, total ≥ per-IP and ≤600000; session 5–120 minutes; invitation 1–168 hours. Relay limits are configured on the relay independently using `SERVERPANEL_PREAUTH_PER_IP` and `SERVERPANEL_PREAUTH_GLOBAL`. Panel policy overrides use `SERVERPANEL_ACCOUNT_SESSION_MINUTES` / `SERVERPANEL_ACCOUNT_INVITATION_HOURS`; `SERVERPANEL_DIRECT_ACCOUNTS_ENABLED=false` disables direct account routes while outbound relay can remain enabled. Existing sessions/invitations keep their original expiry.

The command-line bootstrap below remains available for scripted deployments.

## Trust and roles

The Windows panel is the account authority. It stores users, invitations, revocations and audit records; its session-issuing private key is protected with Windows DPAPI for the launching Windows user. Relays receive only that issuer's **public** key. Client device keys use P-256/SHA-256; the CLI stores an encrypted PKCS#8 private key and asks for its password privately. This is device-key authentication, not WebAuthn/passkeys or MFA. Future browser/Android clients must protect their own keys and present the actual command before signing it; a compromised client can still sign unwanted actions.

| Role | Permissions |
| --- | --- |
| `viewer` | Read sanitized snapshots; list/revoke own sessions |
| `operator` | Viewer permissions plus Start/Stop/Restart and command status for existing local profiles and connected hosts |
| `owner` | Operator permissions plus invitations, user list/disable, any session revocation and personal audit |

Only a locally pinned public key can bootstrap the owner. Remote invitations grant viewer/operator roles, never owner. There is no open registration, password login or remote owner reset. One account currently has one device public key; use a separate invited account for another independent key/device.

## Bootstrap on the panel machine

1. Download the panel and `ServerPanel-SecurityTool-<version>-win-x64` from the same release. Run the following in an interactive PowerShell console from your chosen **private key storage directory**:

   ```powershell
   & 'PATH/ServerPanel.SecurityTool.exe' keygen owner.pem
   ```

   Choose a unique password of at least 12 characters. Keep `owner.pem` private and backed up separately; `owner.pem.public.txt` is public. Neither passwords nor private keys belong in environment variables, Git or a web bundle.

2. Stop the panel before enabling accounts. Back up its main DB and existing control journal. Preserve the existing permanent installation UUID; for a new installation generate a UUID once and save it. Configure the environment of the Windows user that actually starts the panel:

   ```powershell
   $env:SERVERPANEL_INSTANCE_ID = 'YOUR-PERMANENT-INSTALLATION-UUID'
   $env:SERVERPANEL_ACCOUNTS_OWNER_KEY = (Get-Content -Raw owner.pem.public.txt).Trim()
   ```

   These values are public identity settings. Session-only PowerShell variables last only for that shell; arrange protected persistent deployment configuration for normal startup/autostart. Keep an existing `SERVERPANEL_DATABASE_PATH` identical in the export and normal launch.

3. Export the panel's public identity to a **new** file, under the same Windows account and database configuration as the normal panel:

   ```powershell
   $panelProcess = Start-Process 'PATH/ServerPanel.App.exe' -ArgumentList '--accounts-info', 'accounts-info.json' -Wait -PassThru
   if ($panelProcess.ExitCode -ne 0) { throw 'Account identity export failed.' }
   Get-Content accounts-info.json
   ```

   The export bootstraps `<main DB>.security/accounts.db` without starting the GUI/API. It creates the panel issuer key once; later exports preserve it. Changing the UUID/owner pin on this DB fails instead of resetting trust. Exporting is not required on every launch.

4. Copy [accounts-profile.example.json](accounts-profile.example.json) to a private client configuration. Set `connection.instanceId` and `issuerPublicKey` from the export, and replace the example endpoints. Transfer/verify this pin through a trusted channel; do not silently trust `/api/v1/accounts/info` from an unknown relay. The profile contains public settings only. Start the panel normally with the same environment.

Account mode enables the direct account API and signed local command processor. Legacy reader/operator keys are **not accepted** by account-enabled routes. Remove obsolete management keys from deployment configuration. The local host heartbeat/ACK API is unchanged and remains loopback-only.

The direct listener remains `127.0.0.1:5088` by default. Use an HTTPS proxy/VPN for remote access. Expose only the explicit `/api/v1/panel/...` and `/api/v1/accounts/...` routes below; never proxy the legacy `/api/hosts` API. Allocate permanent listener ports through your port registry. Public HTTPS, valid domain/IP certificates and normal TLS validation remain required; `allowPrivateHttp` is an explicit private-IP/loopback diagnostic option.

## Relay configuration

Retain the [relay deployment settings](relay.md): same installation UUID, separate agent transport secret, explicit listener and outbound panel origins. Add on **each relay**:

```powershell
$env:SERVERPANEL_ACCOUNT_ISSUER_PUBLIC_KEY = 'issuerPublicKey FROM THE LOCAL EXPORT'
$env:SERVERPANEL_RELAY_CONTROL_DATABASE = 'ABSOLUTE-PATH/relay.security/control.db'
```

The parent directory must be dedicated and private. New directories receive current-user/SYSTEM/Administrators permissions on Windows or mode 0700 on Unix; an existing broadly accessible directory is rejected. On Linux use an absolute path owned by the relay service user. No new default port is introduced. `SERVERPANEL_RELAY_READ_TOKEN` and `SERVERPANEL_RELAY_CONTROL_TOKEN` are unnecessary and do not bypass account mode. `SERVERPANEL_RELAY_AGENT_TOKEN` remains mandatory and separate; never give it to clients.

Allow the agent's existing session/snapshot/disconnect/control endpoints plus `POST /api/v1/relay/accounts`. Allow clients `GET /api/v1/accounts/info`, `POST /api/v1/accounts/operations`, `GET /api/v1/accounts/operations/<UUID>` and existing panel info/snapshot/command routes. Preserve Authorization, Origin and status codes; disable proxy caching, redirects and credential/body logging. Set exact website origins in `SERVERPANEL_WEB_ORIGINS` / `SERVERPANEL_RELAY_WEB_ORIGINS`. The relay mailbox is bounded, not a generic proxy.

Panel-offline login and new command admission fail closed. Relays require a signed active-session directory no older than 30 seconds. Normal snapshots update about every five seconds: new sessions/invitations and revocations can take that long to appear on a relay; all routes return unavailable when the directory is stale. The panel rechecks its authoritative session DB before actions regardless of the relay's cached view. Revocation cannot undo an already started action or issued host command.

## Invite and manage users

Common CLI options are `--config accounts-profile.json --key owner.pem`. Owner ID is derived from its public key. Invited users add `--user <userId-returned-by-redeem>`. Passwords and invitation tokens are read privately from the console, not arguments.

1. The invited person runs `keygen guest.pem` on their device and sends only `guest.pem.public.txt` to the owner through a trusted channel.
2. The owner runs:

   ```powershell
   ./ServerPanel.SecurityTool.exe invite --config accounts-profile.json --key owner.pem --public-key guest.pem.public.txt --name Alex --role operator
   ```

   Send the returned invitation token securely to that person. It expires after the configured invitation lifetime (24 hours by default), works once and is bound to the supplied public key. Token theft alone cannot register a different key.

3. The invited person runs:

   ```powershell
   ./ServerPanel.SecurityTool.exe redeem --config accounts-profile.json --key guest.pem
   ./ServerPanel.SecurityTool.exe snapshot --config accounts-profile.json --key guest.pem --user RETURNED-USER-UUID
   ```

Other commands (append common options):

| Command | Extra arguments |
| --- | --- |
| `users` | Owner only |
| `sessions` | Own recent sessions; owner sees all |
| `revoke` | `--session SESSION-UUID` |
| `revoke-all` | Own sessions, or owner `--target-user USER-UUID` |
| `disable-user` | Owner `--target-user USER-UUID`; root owner cannot be remotely disabled |
| `audit` | Owner, optional `--after SEQUENCE`, up to 100 records; continue from the last returned ID |
| `snapshot` | Read signed state |
| `command` | `--kind service|host --target ID --action start|stop|restart` |
| `status` | `--request ORIGINAL-REQUEST-UUID` |

Sessions expire after the configured lifetime (15 minutes by default) without refresh; each CLI invocation performs a fresh challenge login. A login challenge lasts two minutes and is single-use. Revocation persists across panel restart. Revoking sessions does **not** invalidate the account's long-term device key: if that key is stolen, disable the user and invite a new key. Owner-key loss/compromise requires controlled local offline recovery with backups; there is no remote recovery backdoor. Store a protected owner key backup before enabling access.

## End-to-end command confirmation

The CLI obtains and verifies a fresh panel-signed snapshot, prints target/name/action/runtime/request ID/expiry and requires typed `YES` **before signing**. The user signature binds installation, panel session, target kind/ID, action, expected runtime, unique request ID, expiry and session token. Both direct and relay paths check it; the panel checks session revocation again before execution and under the local service lock / before host delivery. Requests normally expire in 55 seconds (server maximum 60).

The panel signs command results and account replies. The client verifies the pinned issuer; a relay's unsigned `Queued`/`Dispatched` is transport progress, never confirmed execution. Signed snapshots prevent a relay from silently changing the target name/identity shown for confirmation. A relay can still read snapshots/session bearers, delay, drop or replay permitted data within freshness windows; this is **not payload encryption from the relay** or high availability against a malicious relay. It cannot create valid device signatures or panel outcomes without private keys. Client-side confirmation is only as trustworthy as the device/code displaying it.

Durable request IDs preserve [at-most-once attempts](remote-control.md), including reconnection. On a lost response retain the **original** request and query its ID. Never create a new ID/expiry/session merely to retry an uncertain stop/restart. `Indeterminate` requires inspecting the real target. Host success is a positive host ACK, not independent proof that its OS process stopped.

## Audit, limits and recovery

The panel's audit records account actions, denials with verified known keys and command admission/execution/results, with UTC time, user ID, session correlation UUID, request ID, target ID, action, source and outcome. The session correlation UUID alone is not a bearer credential. No private keys, invitation tokens, session bearers, login nonce or raw operation bodies are written to audit. Unknown unauthenticated traffic is rate-limited without attacker-controlled audit rows. Audit access requires the owner; rows have a hash chain and SQLite UPDATE/DELETE guards. This is append-only at the application level, **not WORM protection against local administrators**. Audit is retained without automatic pruning; monitor and archive disk usage under controlled offline maintenance.

Before authentication/CORS, the panel and relay limit protected route families to 600 requests per actual socket-peer IP/minute and 6000 total/minute, with at most 4096 address buckets. Excess gets 429 and `Retry-After: 60`; no waiting queue. Spoofed `X-Forwarded-For` cannot create buckets. Behind a proxy clients share the proxy's bucket: configure real client/per-IP limits at that trusted proxy too. Relay's authenticated agent/reader budgets and connection/body limits still apply. These bounds do not provide network DDoS protection or redundant hosting.

Account operations are limited to 10,000 cached results/day, 128 users, 128 live invitations, 512 live sessions; account request bodies are at most 64 KiB. The relay keeps at most 128 mailbox entries for five minutes. Signed immutable account operations can be resumed with the same ID and receipt across routes/restarts; the panel caches successful outcomes for 24 hours. Expired challenges are pruned; expired sessions/invitations are removed after an additional day. Command journals keep their existing durable capacity/tombstones.

The main DB upgrades to schema **14** with a pre-upgrade backup, blocking unsafe older binaries. In account mode the command journal moves once to `<main DB>.security/control.db`; the old journal is retained as a recovery copy. An existing account DB with a missing owner-key setting blocks startup instead of falling back to shared keys. A relay without an issuer pin refuses account-mode snapshots. Never resume from the stale journal copy. Journals now contain short-lived signed session proofs; protect them as sensitive data, although no device private key is stored there.

For a complete backup stop panel/relays first and preserve main DB, the entire private `<main DB>.security/` and `<main DB>.security-settings/` directories, relay control journals, UUID/owner/issuer pins and encrypted client keys separately. The GUI/`--backup` and update backup cover **only the main DB**, not the security sidecars. DPAPI recovery requires the original Windows user/profile or an appropriately prepared Windows recovery backup; copying `accounts.db` alone to another machine/user does not restore the issuer key. Do not delete/reset identity or command DBs on a routine error. Lost/rolled-back journals or issuer keys require manual reconciliation and deliberate re-enrolment of trust before new commands.

## SDK and validation

Use `AccountClient` with `AccountConnectionProfile`, then `LoginAsync`. Pass the returned token and pinned `accountIssuerPublicKey` to `PanelConnectionClient`. Use `AccountCrypto.SignCommand` after user confirmation. The implementation in `src/ServerPanel.Connection/AccountCrypto.cs` defines domain-separated P-256/P1363 signatures and canonical command/snapshot fields; other clients must implement the same contract rather than sign arbitrary reserialized JSON. Signed account operations carry their JSON data **as a string**. Never remove signature verification as a fallback. `/info` advertises public identity only and is not a trust-enrolment mechanism.

Windows tests exercise DPAPI persistence, invitation binding/replay, roles, session revocation before queued execution, direct/relay real HTTP, signed replies/snapshots and pre-authentication limits. Packaged Windows/Linux tools perform a crypto/encrypted-key self-test; relay packages keep standalone OS-process smoke checks. No production TLS/NAT/VPN, browser key store, Android UI or live game-server execution is implied.

Design references: [OWASP transaction authorization](https://cheatsheetseries.owasp.org/cheatsheets/Transaction_Authorization_Cheat_Sheet.html) and [session lifecycle](https://cheatsheetseries.owasp.org/cheatsheets/Session_Management_Cheat_Sheet.html).
