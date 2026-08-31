# ServerPanel

Локальная desktop-панель на C# 14 / .NET 10 и Avalonia 12 для наблюдения за приложениями-хостами и управления ими.

Первый вертикальный срез уже включает:

- dashboard со статусами `ONLINE / STALE / OFFLINE`;
- CPU, память, нагрузку, ошибки, uptime, health и версию;
- агрегаты по всем подключенным приложениям;
- встроенный HTTP API на `http://127.0.0.1:5088`;
- очередь команд `start`, `stop`, `restart`;
- event-driven обновление интерфейса сразу после каждого heartbeat;
- фоновое обновление временных статусов `ONLINE / STALE / OFFLINE` без ручной кнопки;
- SQLite-память последних состояний, истории метрик и недоставленных команд.

## Запуск

```powershell
dotnet run --project src/ServerPanel.App
```

Приложение работает через системный трей и не занимает место в панели задач. Закрытие окна скрывает панель, но оставляет API запущенным. Нажмите на значок ServerPanel в трее, чтобы вернуть окно; для полного завершения выберите `Выход` в контекстном меню значка.

API намеренно слушает только loopback. Выставлять его в сеть без TLS, аутентификации и авторизации нельзя.

По умолчанию данные сохраняются в `%LOCALAPPDATA%\ServerPanel\serverpanel.db`. История heartbeat и журнал доставленных команд хранятся 30 дней; последний снимок каждого хоста остаётся до явного удаления в будущей административной функции.

Текущий статус API виден в боковой панели. Ошибка startup/bind записывается в `serverpanel.log` рядом с БД, поэтому занятый или запрещённый Windows-порт больше не остаётся незаметным.

Настройки процесса:

| Переменная | По умолчанию | Назначение |
|---|---:|---|
| `SERVERPANEL_DATABASE_PATH` | `%LOCALAPPDATA%\ServerPanel\serverpanel.db` | Путь к SQLite-файлу |
| `SERVERPANEL_API_PORT` | `5088` | Порт loopback API |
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
  "health": "Healthy"
}
```

Затем забирает накопленные команды. Каждая команда возвращается только один раз:

```http
GET http://127.0.0.1:5088/api/hosts/public-web/commands
```

Пример фонового клиента для ASP.NET Core:

```csharp
using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:5088") };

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
        health = "Healthy"
    }, stoppingToken);

    var commands = await http.GetFromJsonAsync<HostCommand[]>(
        "/api/hosts/public-web/commands", stoppingToken) ?? [];
    // Применить разрешенные команды внутри собственного процесса.
    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
}
```

Дополнительные endpoints:

| Метод | Маршрут | Назначение |
|---|---|---|
| `GET` | `/health` | Проверка API панели |
| `GET` | `/api/hosts` | Снимок всех хостов |
| `GET` | `/api/summary` | Агрегированная статистика |
| `GET` | `/api/storage` | Состояние длительного хранилища |
| `GET` | `/api/hosts/{id}/history?limit=120` | История метрик хоста, до 1000 samples |
| `POST` | `/api/hosts/{id}/commands` | Положить команду в очередь |

## Проверка

```powershell
dotnet build ServerPanel.slnx -c Debug
dotnet test ServerPanel.slnx -c Debug --no-build
```

Следующий security-срез — API-key/подпись для хостов и отдельная модель разрешений на управляющие команды. SQLite-файл сейчас не зашифрован: не отправляйте в heartbeat секреты, токены или персональные данные.
