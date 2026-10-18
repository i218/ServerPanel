# ServerPanel

[English](README.md) | **Русский**

Локальная desktop-панель на C# 14 / .NET 10 и Avalonia 12 для наблюдения за приложениями-хостами и управления ими.

Для запуска из исходников требуется .NET 10 SDK.

Первый вертикальный срез уже включает:

- dashboard со статусами `ONLINE / STALE / OFFLINE`;
- CPU, память, нагрузку, ошибки, uptime, health и версию;
- агрегаты по всем подключенным приложениям;
- встроенный HTTP API на `http://127.0.0.1:5088`;
- очередь команд `start`, `stop`, `restart`;
- срок актуальности команд 60 секунд и привязка Stop/Restart к сеансу, чтобы не выполнить старые действия после перезапуска клиента;
- сохраняемые сообщения клиентов и видимые ответы на команды; текст сообщения сам по себе ничего не выполняет;
- аренда команд с подтверждением исполнения и повторной выдачей после таймаута;
- локальные профили приложений с запуском и остановкой процессов из GUI;
- настраиваемая остановка: закрытие главного окна с таймаутом или немедленное завершение дерева процессов;
- Shift + удержание Stop 5 секунд с обратным отсчётом для принудительного завершения выбранного локального процесса;
- окружение каждого профиля и обязательные ссылки на секреты из переменных Windows без записи самих секретов в SQLite;
- ротация `stdout`/`stderr`, долговременный журнал событий и быстрый переход к папке логов;
- вкладки Status/Output для выбранного хоста или сервиса: последние 500 записей вывода в SQLite; локальные процессы захватываются автоматически, подключённые клиенты отправляют пакеты через `/api/hosts/{id}/output`;
- категории приложений с группировкой подключённых хостов и локальных сервисов;
- ограниченный автоматический перезапуск локальных процессов после аварийного выхода;
- необязательная HTTP-проверка здоровья локального сервиса;
- общий поиск, фильтр категорий и долговременная лента событий процессов;
- фильтр событий за час, сутки, неделю или всю сохранённую историю;
- боковая навигация Overview / Services / Events / Settings вместо внутренних вкладок; backup и автозапуск панели находятся в Settings;
- явные выключенные по умолчанию настройки запуска панели и выбранных сервисов при входе в Windows;
- уведомления Windows о выходе локального процесса и ухудшении его HTTP health check;
- event-driven обновление интерфейса сразу после каждого heartbeat;
- фоновое обновление временных статусов `ONLINE / STALE / OFFLINE` без ручной кнопки;
- SQLite-память последних состояний, истории метрик и недоставленных команд.

## Запуск

```powershell
dotnet run --project src/ServerPanel.App
```

Приложение работает через системный трей и не занимает место в панели задач. Закрытие окна скрывает панель, но оставляет API запущенным. Нажмите на значок ServerPanel в трее, чтобы вернуть окно; для полного завершения выберите `Выход` в контекстном меню значка.

API намеренно слушает только loopback. Текущий сценарий — локальная панель для ботов, сайтов, фоновых приложений и игровых серверов на этой машине. Выставлять API в сеть нельзя.

По умолчанию данные сохраняются в `%LOCALAPPDATA%\ServerPanel\serverpanel.db`. История heartbeat и журнал доставленных команд хранятся 30 дней; последний снимок каждого хоста остаётся до явного удаления в будущей административной функции.

Вывод локально запускаемых процессов пишется в `%LOCALAPPDATA%\ServerPanel\logs\<profile-id>\stdout.log` и `stderr.log` (либо рядом с переопределённой БД). Каждый файл ограничен 5 МБ и имеет до трёх архивов. События запуска, остановки, выхода и изменения настроек сохраняются в SQLite на срок общего retention и отображаются в карточке сервиса.

Текущий статус API виден в боковой панели. Ошибка startup/bind записывается в `serverpanel.log` рядом с БД, поэтому занятый или запрещённый Windows-порт больше не остаётся незаметным.

Настройки процесса:

| Переменная | По умолчанию | Назначение |
|---|---:|---|
| `SERVERPANEL_DATABASE_PATH` | `%LOCALAPPDATA%\ServerPanel\serverpanel.db` | Путь к SQLite-файлу |
| `SERVERPANEL_API_PORT` | `5088` | Порт loopback API; `0` выбирает свободный порт для диагностики |
| `SERVERPANEL_RETENTION_DAYS` | `30` | Retention истории, от 1 до 3650 дней |

## Подключение хоста

Хост раз в 5–10 секунд отправляет heartbeat:

```http
POST http://127.0.0.1:5088/api/hosts/public-web/heartbeat
Content-Type: application/json

{
  "name": "Public website",
  "environment": "Production",
  "address": "https://example.test",
  "cpuPercent": 27.4,
  "memoryMb": 642,
  "requestsPerMinute": 1280,
  "errorRatePercent": 0.18,
  "uptimeSeconds": 86400,
  "version": "1.4.2",
  "health": "Healthy",
  "category": "Sites"
}
```

Затем забирает команды в аренду. У команды стабильный `id` и временный `leaseToken`; хост подтверждает результат через ACK. Если подтверждение не пришло за 30 секунд, панель выдаёт команду снова. Поэтому доставка имеет семантику at-least-once: обработчик обязан быть идемпотентным по `id`.

```http
GET http://127.0.0.1:5088/api/hosts/public-web/commands
```

Пример фонового клиента для ASP.NET Core:

```csharp
using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:5088") };
var sessionId = Guid.NewGuid().ToString("N"); // once per client process startup

while (!stoppingToken.IsCancellationRequested)
{
    await http.PostAsJsonAsync("/api/hosts/public-web/heartbeat", new
    {
        name = "Public website",
        environment = "Production",
        address = "https://example.test",
        cpuPercent = 24.1,
        memoryMb = 612,
        requestsPerMinute = 1200,
        errorRatePercent = 0.12,
        uptimeSeconds = (long)TimeSpan.FromMilliseconds(Environment.TickCount64).TotalSeconds,
        version = "1.4.2",
        health = "Healthy",
        category = "Sites",
        sessionId
    }, stoppingToken);

    var commands = await http.GetFromJsonAsync<HostCommand[]>(
        $"/api/hosts/public-web/commands?sessionId={sessionId}", stoppingToken) ?? [];
    foreach (var command in commands)
    {
        if (command.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
            command.TargetSessionId is not null && command.TargetSessionId != sessionId)
            continue;
        var succeeded = false;
        string? result;
        try
        {
            await HandleCommandAsync(command, stoppingToken); // allowlist + idempotency by Id
            succeeded = true;
            result = "completed";
        }
        catch (Exception exception)
        {
            result = exception.GetType().Name;
        }

        using var ack = await http.PostAsJsonAsync(
            $"/api/hosts/public-web/commands/{command.Id}/ack",
            new { leaseToken = command.LeaseToken, sessionId, succeeded, result }, stoppingToken);
        ack.EnsureSuccessStatusCode();
    }
    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
}

public sealed record HostCommand(string Id, string Action, DateTimeOffset CreatedAtUtc,
    string Status, DateTimeOffset LeaseExpiresAtUtc, string LeaseToken,
    DateTimeOffset ExpiresAtUtc, string? TargetSessionId);
```

Дополнительные endpoints:

| Метод | Маршрут | Назначение |
|---|---|---|
| `GET` | `/health` | Проверка API панели |
| `GET` | `/api/hosts` | Снимок всех хостов |
| `GET` | `/api/summary` | Агрегированная статистика |
| `GET` | `/api/storage` | Состояние длительного хранилища |
| `POST` | `/api/hosts/{id}/output` | Принять 1–100 строк вывода (`lines`, а для сеансовых хостов также `sessionId`) |
| `GET` | `/api/hosts/{id}/output?limit=500` | Прочитать ограниченный хвост вывода |
| `POST` | `/api/hosts/{id}/messages` | Принять сообщение клиента (`message`, необязательный GUID `id`) |
| `GET` | `/api/hosts/{id}/messages?limit=100` | Сообщения одного хоста |
| `GET` | `/api/messages?limit=100` | Сообщения всех хостов |
| `GET` | `/api/hosts/{id}/history?limit=120` | История метрик хоста, до 1000 samples |
| `POST` | `/api/hosts/{id}/commands` | Положить команду в очередь |
| `GET` | `/api/hosts/{id}/commands/history?limit=100` | История состояний команд |
| `POST` | `/api/hosts/{id}/commands/{commandId}/ack` | Подтвердить успех или ошибку для действующей аренды |

## Проверка

Команды выдаются повторно только в пределах 60 секунд от постановки в очередь. Уже действующая аренда допускает ACK до своего срока; это не таймаут выполнения. Новый `sessionId` создаётся один раз на запуск процесса клиента и передаётся в heartbeat, опрос команд и ACK. Stop/Restart прежнего сеанса отменяются. Старые клиенты без ID сеанса совместимы, но защищены только TTL. При переходе на SQLite v10 старые незавершённые команды сразу истекают, а не исполняются после обновления. [Инструкция о сроках и сеансах](docs/инструкции/срок-и-сеансы-команд.md).

### Ответы клиентов

Зарегистрированный хост может отправить `{"message":"Players are online. Send Stop again if yes."}` на `/api/hosts/{id}/messages`. Сообщение — обычный текст до 2000 символов. Необязательный GUID `id` из 32 символов позволяет повторить отправку без дублей. Поле `result` существующего ACK также отображается как ответ при действующей аренде.

Сообщения сразу появляются в карточке хоста, Events и боковой панели. Они сохраняются в SQLite и backup на срок общего retention. Смыслом ответа и подтверждением занимается клиент: панель не выполняет и не повторяет команды на основании текста. Повторный ручной Stop создаёт новую команду. Не передавайте секреты и персональные данные в сообщениях. Схема v9 переносит старые результаты команд; перед миграцией создаётся backup.

[Сообщения клиентов и ответы на команды](docs/инструкции/сообщения-клиентов.md).

[Подключение хоста](docs/инструкции/подключение-хоста.md).

[Вкладки Status/Output и последние логи](docs/инструкции/вывод-и-логи.md).

[Настройка остановки локальных сервисов](docs/инструкции/остановка-локальных-сервисов.md).

[Переменные окружения и ссылки на секреты](docs/инструкции/переменные-окружения.md).

[Фильтр событий по периоду](docs/инструкции/фильтр-событий.md).

[Автозапуск при входе в Windows](docs/инструкции/автозапуск-при-входе.md).

Кнопка **Back up data** создаёт проверенную SQLite-копию при работающей панели. Доступны также `--backup` и `--restore`; восстановление выполняется в новый файл. [Инструкция резервирования и восстановления](docs/инструкции/резервирование-и-восстановление.md).

```powershell
dotnet build ServerPanel.slnx -c Debug
dotnet test ServerPanel.slnx -c Debug --no-build
```

Локальные профили запуска хранят EXE, аргументы, рабочую папку, категорию и политику восстановления в SQLite. При включённом автоперезапуске панель делает ограниченное число попыток с увеличивающейся задержкой; ручная остановка никогда не запускает восстановление. Процессы продолжают работать после выхода из панели; при следующем запуске ServerPanel подключается к сохранённому PID только если совпали путь к EXE и время старта. Чужие процессы по имени не ищутся. Автозапуск при входе настраивается отдельно для панели и каждого профиля. Подробный вектор развития находится в [roadmap](docs/планы/развитие.md). SQLite-файл не зашифрован: не отправляйте в heartbeat секреты, токены или персональные данные. Обычные значения окружения профиля сохраняются открытым текстом; для учётных данных используйте ссылки на переменные с секретами. Дочернее приложение всё равно может вывести секреты в захваченные логи.

`HandleCommandAsync` реализуется самим хостом: ограничивайте действия разрешённым списком и обеспечивайте идемпотентность исполнения. Цикл выше — пример интеграции, не самостоятельное готовое приложение.

## Языки документации

`README.md` — основной вход на английском, `README.ru.md` — русская версия. При изменении возможностей, конфигурации и API-примеров обновляем оба файла и включаем оба в релизные пакеты.
