# Automatic updates / Автообновление

## English

Windows x64 single-file releases check the public [GitHub Releases](https://github.com/i218/ServerPanel/releases) stable channel 15 seconds after startup and every six hours. No account, token or private-repository support is needed. Development builds do not self-update.

In **Settings → Updates**, automatic updates are enabled by default. Disable the checkbox to stop automatic checks and installation; manual **Check for updates** and **Install and restart** remain available. A prepared update waits until the window is hidden in the tray and GUI actions have finished. The loopback API briefly goes offline during restart; clients should retry. Managed services are not stopped or started by the updater. Normal service recovery/monitoring resumes after restart.

Only newer stable `vMAJOR.MINOR.PATCH` releases are accepted. The exact `ServerPanel-VERSION-win-x64.zip` and `.zip.sha256` assets are downloaded. SHA-256 must match both the checksum file and GitHub's asset digest. Archive paths, duplicates, symlinks, size limits and the clean-release `release.json` manifest are validated. SHA-256 provides integrity, not an independent publisher signature: trust remains in this repository/account and HTTPS. Protect release publishing permissions.

Before shutdown, the panel checks install-folder write access and creates a consistent SQLite backup under `<database-folder>/backups/before-update-*.db`. An out-of-process copy of the current EXE waits up to 60 seconds for the exact panel PID/start time to exit; it never kills processes. It rechecks hashes, replaces only `ServerPanel.App.exe` in the existing folder and restarts with the same database, API port and retention. A hidden update stays in the tray; Windows-login service autostart is **not** rerun.

The previous EXE remains beside the application as `ServerPanel.App.exe.previous-<id>`. Replacement errors or immediate process-launch errors trigger an attempt to restart the previous executable. This is not health-checked rollback: a process that launches but subsequently fails needs manual recovery. Database backups are never automatically restored because a newer version may have migrated the schema. Use `--restore` into a **new** database if needed.

Preferences and staging: `%LOCALAPPDATA%\ServerPanel\updates`. Each attempt has a GUID folder; the helper writes `result.txt` there. Cache, previous EXEs and database backups are retained for diagnosis/recovery; remove old ones manually after confirming the new panel works. The preference stores only a Boolean. No elevation is requested: use a writable permanent install folder. Downloaded documentation does not overwrite working data.

Network errors, unavailable/private releases, rate limits, disk/permission failures or checksum failures leave the running version intact. Retry manually or wait six hours. A corrupt preference file disables unattended updates until explicitly enabled again.

Version 1.13.1 and older have no updater: **install 1.14.0 manually once** to enable future automatic updates.

Developer verification: after building a clean tagged package, run `./releases/test-updater.ps1 -Package ./releases/ServerPanel-VERSION-win-x64.zip` in PowerShell 7.6, with no other panel running. This uses an isolated database and dynamic port 0, exercises the real helper/replacement/API restart, and retains a `releases/.staging-smoke-*/smoke-result.json` report. It terminates only its own test panel/helper processes and does not verify visual GUI behavior.

## Русский

Переносимая Windows x64 сборка проверяет стабильные публичные GitHub Releases через 15 секунд после запуска и затем каждые 6 часов. Токены не нужны. Сборки для разработки сами себя не обновляют.

В **Settings → Updates** автообновление включено по умолчанию. Галочка отключает автоматические проверки и установку; ручные **Check for updates** и **Install and restart** доступны независимо от неё. Скачанный апдейт ждёт сворачивания окна в трей и завершения действий GUI. При перезапуске API ненадолго недоступен — клиенты должны повторять запросы. Установщик не останавливает и не запускает сервисы; обычный мониторинг/восстановление продолжается после перезапуска. Автозапуск сервисов при входе в Windows повторно не выполняется.

Принимаются только новые стабильные версии `vMAJOR.MINOR.PATCH` и точные имена пакетов Windows x64. Проверяются SHA-256 из файла и GitHub API, структура ZIP, ограничения размера и манифест чистого релиза. SHA-256 — проверка целостности, а не независимая подпись издателя: источником доверия остаются репозиторий GitHub и HTTPS.

Перед выходом проверяется право записи рядом с EXE и создаётся согласованный backup БД: `<папка-БД>/backups/before-update-*.db`. Копия текущего EXE работает отдельным установщиком: до 60 секунд ждёт завершения именно исходного процесса панели, перепроверяет хеши, заменяет только EXE и запускает панель с прежними БД, портом и сроком хранения. Процессы принудительно не завершаются, повышение прав не запрашивается.

Предыдущий EXE сохраняется рядом как `ServerPanel.App.exe.previous-<id>`. При ошибке замены или непосредственно запуска выполняется попытка вернуть/запустить прежнюю версию. Последующее падение уже запущенной программы автоматически не откатывается. Backup БД автоматически не восстанавливается: новая версия могла обновить схему; используйте `--restore` в **новую** БД.

Галочка и файлы обновлений: `%LOCALAPPDATA%\ServerPanel\updates`. Результат установщика: `<GUID>/result.txt`. Кеш, прежние EXE и backup БД сохраняются; старые удаляйте вручную после проверки работоспособности. Нужна постоянная папка установки с правом записи. Сетевые ошибки, закрытый релиз, лимиты API, неверный хеш или нехватка места не заменяют работающую версию. Повторная проверка — через 6 часов либо вручную. Повреждённая настройка отключает автоматическую установку.

На 1.13.1 и ниже обновлятора нет: **1.14.0 нужно установить вручную один раз**.
