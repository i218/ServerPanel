# Troubleshooting

[Русский](Troubleshooting-RU.md) · [Home](Home.md)

| Symptom | Check |
|---|---|
| Window closed, process remains | Closing/minimizing hides it. Use tray **Exit / Выход** to stop the panel. |
| Second EXE shows no window | A panel may already own the current Windows user/session. Open its tray icon or Exit it first. |
| Host is STALE/OFFLINE | Verify heartbeat cadence, client errors and panel address. 15/45-second thresholds are age-based. |
| Child says No link | Its parent is absent or older than 45 seconds. A fresh child heartbeat does not repair the ancestor. |
| Parent remains flat | Send parentId every child heartbeat. Use the exact ID, not display name. |
| No branch buttons | The controller must implement and advertise supportsBranchControl:true with its current session. |
| Command expired/cancelled | TTL is 60 seconds; session changes cancel bound commands. Do not replay cached commands blindly. |
| Reply requests confirmation | Read **Messages**. The client decides how a second command confirms the request. |
| Output empty after heartbeat | Heartbeat does not contain logs. Send output batches or launch the local process through the panel. |
| Output stopped after panel restart | Existing stdout/stdin pipes cannot be recaptured. Use the client bridge or a suitable profile restart. |
| Input disabled | Opt in with supportsConsoleInput+sessionId, or enable stdin before starting the local profile. |
| Console is not following | End/Shift+Down resumes following. Upward scrolling pauses it. Check the output filter too. |
| Local profile cannot start | Check executable, working directory, required secret sources and Events. Save launch settings first. |
| Services did not start on opening panel | Profile login startup runs on the Windows-login launch, not ordinary EXE launch. |
| Remote outcome is Indeterminate | Reconcile actual state and query the original request ID. Do not auto-repeat side effects with a new ID. |
| Relay unavailable | Check HTTPS, agent credential, instance UUID and a fresh connector publish. Replicas need their own configured identity/state. |
| GUI settings not applied | Protected remote settings apply after tray Exit/restart. |
| Updater unavailable | Check public release, network/API limits, disk space, hashes and writable installation folder. |

## Diagnostic files

The sidebar shows the API state. `serverpanel.log` lives next to the DB and records startup/bind failures. Managed-service logs live in `logs/<profile-id>/stdout.log` and `stderr.log`. Updater results live under `%LOCALAPPDATA%\ServerPanel\updates/<GUID>/result.txt`.

For isolated diagnostics `SERVERPANEL_API_PORT=0` selects an available loopback port. Do not change working service ports or remove databases to troubleshoot.

When reporting a problem include panel version, action, expected/actual outcome and relevant redacted log lines. Remove access tokens, invite tokens, private keys, session proofs and personal data before posting.

[Host integration](Host-integration.md) · [Console](../инструкции/консольный-ввод.md) · [Accounts](../accounts.md) · [Backup](Backup.md)
