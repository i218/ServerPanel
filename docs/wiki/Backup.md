# Backup and recovery

[Русский](../инструкции/резервирование-и-восстановление.md) · [Home](Home.md)

## Panel database backup

In **Settings → Back up data**, create a checked SQLite backup under `backups/` next to the active DB. It includes host/profile data, commands, messages, metric/process history and retained output. Disk logs are copied separately.

CLI commands do not open the panel:

```powershell
& .\ServerPanel.App.exe --backup 'D:\Backups\panel.db'
& .\ServerPanel.App.exe --restore 'D:\Backups\panel.db' 'D:\Recovered\panel.db'
```

Use a new destination: existing files are not overwritten. Exit 0 means success, 1 means failure. Online backup includes committed WAL changes; copying only a running .db file is not equivalent.

Restore creates a new DB, migrates and checks it, clears saved process identities and does not launch profiles. Exit the panel before switching `SERVERPANEL_DATABASE_PATH`. Reconcile already running services before starting restored profiles, to avoid duplicates.

## Full installation backup

The standard DB backup **does not include security sidecars**. For consistent full backup stop panel and relay, then preserve together:

- Main DB.
- `<main DB>.security/` account/issuer/control data.
- `<main DB>.security-settings/` protected desktop settings.
- Legacy panel `.control.db` and relay control journals if used.
- Logs and separately protected client/device key backups.

Follow [Accounts](../accounts.md) and [Remote control](../remote-control.md) for exact locations and recovery constraints. DPAPI-protected material belongs to the Windows user/machine context. Losing or rolling back command journals loses deduplication evidence: reconcile actual process/host state before new commands.

## Migration

The 1.22.0 main DB schema is **15**. Before upgrading an older schema the panel creates a checked `backups/before-vN-to-v15-*.db`. Do not open an upgraded DB with an older binary. The update helper keeps the previous EXE, but does not automatically restore the old DB.

Backups and logs can contain messages, command input and secrets printed by a client. They are not automatically encrypted or deleted by ordinary DB backup.

[Updater behavior and recovery](../auto-update.md) · [Troubleshooting](Troubleshooting.md)
