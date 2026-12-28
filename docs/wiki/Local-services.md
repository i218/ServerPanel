# Local services

[Русский](Local-services-RU.md) · [Home](Home.md)

## Add and configure

Open **Services → Add executable…**, select an executable and inspect its Status card. Stop the service before editing launch settings. Configure arguments, working directory and category, then choose **Save launch settings**. Changes apply on its next launch.

Use **Start / Restart / Stop** for the selected profile. The panel records the process identity using PID, executable path and start time. It can reattach a known still-running process after panel restart; an arbitrary externally started process is not adopted just because its name matches.

## Stop and recovery

Normal Stop asks the main window to close, waits the configured 1–120 seconds, then terminates the tree if needed. With no main window it terminates immediately. An optional profile setting skips graceful close.

Hold **Shift + the local Stop button for five seconds** to force termination with a visible countdown. Releasing Shift or the button cancels it. The selected process identity must still match.

Automatic crash restart is a separate opt-in with a bounded attempt count. Manual Stop cancels pending recovery. An optional HTTP health-check URL reports service health; it does not replace the process identity checks.

## Environment and secrets

`Environment` accepts one `NAME=VALUE` per line. Values are stored in plain text in SQLite and backups; use this field for ordinary configuration.

`Required secrets` stores references, not values:

```text
BOT_TOKEN=MY_BOT_TOKEN
```

The left name is exposed to the child process; the right name is an existing Windows environment variable. Define the source outside the panel. A missing or empty required source blocks launch. Resolved values are not saved in the panel DB, but the child can still print them in its own logs. This is not process isolation.

## Login startup

Panel and profile startup are independent opt-ins. In Settings enable **Start panel at Windows login**, then **Apply Windows startup**. For the stopped profile enable **Start this service at Windows login**, then save settings.

Marked profiles start when the panel is launched by Windows login, after API startup succeeds. A normal double-click of the panel EXE does not start them. This is user login startup, not a Windows service or machine-boot daemon.

## Output

The panel captures stdout/stderr for processes it launches. SQLite keeps the latest 500 original records per entry; disk logs are rotated at 5 MB with up to three archives. Old pipes cannot be reattached after a panel restart: use an application bridge or restart the profile at a suitable time for new capture.

Enable stdin on a stopped profile and restart it through the panel to use Output input. It is disabled by default. Panel exit closes stdin (EOF); execution after writing a line is not independently confirmed.

[Console/input](../инструкции/консольный-ввод.md) · [Detailed stop rules](../инструкции/остановка-локальных-сервисов.md) · [Environment reference](../инструкции/переменные-окружения.md) · [Login startup reference](../инструкции/автозапуск-при-входе.md)
