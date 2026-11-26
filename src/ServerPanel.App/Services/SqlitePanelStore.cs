using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed class SqlitePanelStore : IPanelStore
{
    private const int SchemaVersion = 14;
    private readonly object _gate = new();
    private readonly string _connectionString;
    private readonly TimeProvider _timeProvider;
    private DateTimeOffset _nextPruneUtc;

    public SqlitePanelStore(string databasePath, int retentionDays = 30, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("Database path is required.", nameof(databasePath));
        if (retentionDays < 1)
            throw new ArgumentOutOfRangeException(nameof(retentionDays), "Retention must be at least one day.");

        DatabasePath = Path.GetFullPath(databasePath);
        RetentionDays = retentionDays;
        _timeProvider = timeProvider ?? TimeProvider.System;
        var directory = Path.GetDirectoryName(DatabasePath)
            ?? throw new ArgumentException("Database path must include a directory.", nameof(databasePath));
        Directory.CreateDirectory(directory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
        }.ToString();

        try { Initialize(); }
        catch
        {
            Dispose();
            throw;
        }
        _nextPruneUtc = _timeProvider.GetUtcNow().AddDays(1);
    }

    public string DatabasePath { get; }
    public int RetentionDays { get; }

    public string CreateBackup(string destinationPath)
    {
        var destination = Path.GetFullPath(destinationPath);
        if (File.Exists(destination) || File.Exists(destination + "-wal") || File.Exists(destination + "-shm"))
            throw new IOException("Choose a new file for the backup.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        lock (_gate)
        {
            using var source = OpenConnection();
            using var target = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = destination,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            }.ToString());
            target.Open();
            source.BackupDatabase(target);
            VerifyDatabase(target);
        }
        return destination;
    }

    public static void RestoreToNewDatabase(string backupPath, string destinationPath)
    {
        var destination = Path.GetFullPath(destinationPath);
        if (File.Exists(destination) || File.Exists(destination + "-wal") || File.Exists(destination + "-shm"))
            throw new IOException("Restore requires a new destination file.");
        var staging = destination + $".{Guid.NewGuid():N}.restoring";
        try
        {
            RestoreCore(backupPath, staging);
            File.Move(staging, destination);
        }
        finally
        {
            foreach (var file in new[] { staging, staging + "-wal", staging + "-shm" })
                if (File.Exists(file)) File.Delete(file);
        }
    }

    private static void RestoreCore(string backupPath, string destinationPath)
    {
        var sourcePath = Path.GetFullPath(backupPath);
        var destination = Path.GetFullPath(destinationPath);
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("Backup was not found.", sourcePath);
        if (File.Exists(destination) || File.Exists(destination + "-wal") || File.Exists(destination + "-shm"))
            throw new IOException("Restore requires a new destination file.");
        using (var source = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString()))
        {
            source.Open();
            VerifyDatabase(source);
            using var version = source.CreateCommand();
            version.CommandText = "PRAGMA user_version;";
            var schema = Convert.ToInt32(version.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (schema < 1 || schema > SchemaVersion)
                throw new InvalidOperationException("Backup has an unsupported schema.");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var target = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = destination,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            }.ToString());
            target.Open();
            source.BackupDatabase(target);
        }
        using var restored = new SqlitePanelStore(destination);
        _ = restored.LoadHosts();
        _ = restored.LoadManagedServices();
        using var connection = restored.OpenConnection();
        using var clear = connection.CreateCommand();
        clear.CommandText = "UPDATE managed_services SET process_id = NULL, process_started_utc = NULL;";
        clear.ExecuteNonQuery();
        VerifyDatabase(connection);
    }

    private static void VerifyDatabase(SqliteConnection connection)
    {
        using var check = connection.CreateCommand();
        check.CommandText = "PRAGMA integrity_check;";
        if (!string.Equals(check.ExecuteScalar()?.ToString(), "ok", StringComparison.Ordinal))
            throw new InvalidDataException("SQLite integrity check failed.");
        check.CommandText = "PRAGMA foreign_key_check;";
        using var reader = check.ExecuteReader();
        if (reader.Read()) throw new InvalidDataException("SQLite foreign key check failed.");
    }

    public IReadOnlyList<HostSnapshot> LoadHosts()
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, name, environment, address, cpu_percent, memory_mb,
                       requests_per_minute, error_rate_percent, uptime_seconds,
                       version, health, last_seen_utc, category, session_id
                FROM hosts
                ORDER BY name COLLATE NOCASE;
                """;
            using var reader = command.ExecuteReader();
            var hosts = new List<HostSnapshot>();
            while (reader.Read())
                hosts.Add(ReadHost(reader));
            return hosts;
        }
    }

    public void SaveHeartbeat(HostSnapshot snapshot)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using (var upsert = connection.CreateCommand())
            {
                upsert.Transaction = transaction;
                upsert.CommandText = """
                    INSERT INTO hosts (
                        id, name, environment, address, cpu_percent, memory_mb,
                        requests_per_minute, error_rate_percent, uptime_seconds,
                        version, health, last_seen_utc, category, session_id)
                    VALUES (
                        $id, $name, $environment, $address, $cpu, $memory,
                        $requests, $errors, $uptime, $version, $health, $recorded, $category, $session)
                    ON CONFLICT(id) DO UPDATE SET
                        name = excluded.name,
                        environment = excluded.environment,
                        address = excluded.address,
                        cpu_percent = excluded.cpu_percent,
                        memory_mb = excluded.memory_mb,
                        requests_per_minute = excluded.requests_per_minute,
                        error_rate_percent = excluded.error_rate_percent,
                        uptime_seconds = excluded.uptime_seconds,
                        version = excluded.version,
                        health = excluded.health,
                        last_seen_utc = excluded.last_seen_utc,
                        category = excluded.category,
                        session_id = excluded.session_id;
                    """;
                AddSnapshotParameters(upsert, snapshot);
                upsert.ExecuteNonQuery();
            }

            using (var history = connection.CreateCommand())
            {
                history.Transaction = transaction;
                history.CommandText = """
                    INSERT INTO heartbeat_history (
                        host_id, cpu_percent, memory_mb, requests_per_minute,
                        error_rate_percent, health, recorded_at_utc)
                    VALUES ($id, $cpu, $memory, $requests, $errors, $health, $recorded);
                    """;
                AddMetricParameters(history, snapshot);
                history.ExecuteNonQuery();
            }

            RefreshCommandSafety(connection, transaction);
            transaction.Commit();

            var now = _timeProvider.GetUtcNow();
            if (now >= _nextPruneUtc)
            {
                PruneExpiredRecords(connection);
                _nextPruneUtc = now.AddDays(1);
            }
        }
    }

    public void EnqueueCommand(string hostId, HostCommand hostCommand)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO host_commands (id, host_id, action, created_at_utc, expires_at_utc, target_session_id, input)
                VALUES ($id, $hostId, $action, $created, $expires, $session, $input);
                """;
            command.Parameters.AddWithValue("$id", hostCommand.Id);
            command.Parameters.AddWithValue("$hostId", hostId);
            command.Parameters.AddWithValue("$action", hostCommand.Action);
            command.Parameters.AddWithValue("$created", Format(hostCommand.CreatedAtUtc));
            command.Parameters.AddWithValue("$expires", Format(hostCommand.ExpiresAtUtc ?? hostCommand.CreatedAtUtc + HostRegistry.CommandLifetime));
            command.Parameters.AddWithValue("$session", (object?)hostCommand.TargetSessionId ?? DBNull.Value);
            command.Parameters.AddWithValue("$input", (object?)hostCommand.Input ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<HostCommand> LeaseCommands(string hostId, TimeSpan leaseDuration, string? sessionId = null)
    {
        if (leaseDuration < TimeSpan.FromSeconds(5) || leaseDuration > TimeSpan.FromMinutes(10))
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), "Lease duration must be between 5 seconds and 10 minutes.");

        lock (_gate)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            var commands = new List<HostCommand>();
            var leasedCommands = new List<HostCommand>();
            var now = _timeProvider.GetUtcNow();
            RefreshCommandSafety(connection, transaction);
            if (GetHostSession(connection, transaction, hostId) != sessionId)
            {
                transaction.Commit();
                throw new InvalidOperationException("Current sessionId is required; send heartbeat before polling.");
            }
            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT id, action, created_at_utc, expires_at_utc, target_session_id, input
                    FROM host_commands
                    WHERE host_id = $hostId
                      AND (status = 'Pending' OR (status = 'Leased' AND lease_expires_at_utc <= $now AND id NOT LIKE 'remote-%'))
                    ORDER BY created_at_utc, id
                    LIMIT 100;
                    """;
                select.Parameters.AddWithValue("$hostId", hostId);
                select.Parameters.AddWithValue("$now", Format(now));
                using var reader = select.ExecuteReader();
                while (reader.Read())
                    commands.Add(new HostCommand(reader.GetString(0), reader.GetString(1), Parse(reader.GetString(2)),
                        "Pending", LeaseExpiresAtUtc: now + leaseDuration, LeaseToken: Guid.NewGuid().ToString("N"),
                        ExpiresAtUtc: Parse(reader.GetString(3)), TargetSessionId: reader.IsDBNull(4) ? null : reader.GetString(4),
                        Input: reader.IsDBNull(5) ? null : reader.GetString(5)));
            }

            if (commands.Count > 0)
            {
                using var lease = connection.CreateCommand();
                lease.Transaction = transaction;
                lease.CommandText = """
                    UPDATE host_commands
                    SET status = 'Leased', lease_expires_at_utc = $expires,
                        lease_token = $token, delivered_at_utc = $delivered
                    WHERE id = $id
                      AND (status = 'Pending' OR (status = 'Leased' AND lease_expires_at_utc <= $delivered));
                    """;
                var deliveredParameter = lease.Parameters.Add("$delivered", SqliteType.Text);
                var expiresParameter = lease.Parameters.Add("$expires", SqliteType.Text);
                var tokenParameter = lease.Parameters.Add("$token", SqliteType.Text);
                var idParameter = lease.Parameters.Add("$id", SqliteType.Text);
                foreach (var command in commands)
                {
                    deliveredParameter.Value = Format(now);
                    expiresParameter.Value = Format(command.LeaseExpiresAtUtc!.Value);
                    tokenParameter.Value = command.LeaseToken!;
                    idParameter.Value = command.Id;
                    if (lease.ExecuteNonQuery() == 1)
                        leasedCommands.Add(command);
                }
            }

            transaction.Commit();
            return leasedCommands.Select(command => command with { Status = "Leased" }).ToArray();
        }
    }

    public bool AcknowledgeCommand(string hostId, string commandId, CommandAcknowledgement acknowledgement)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE host_commands
                SET status = $status, acknowledged_at_utc = $acknowledged, succeeded = $succeeded,
                    result = $result, lease_expires_at_utc = NULL, lease_token = NULL
                WHERE host_id = $hostId AND id = $id AND status = 'Leased'
                  AND lease_token = $token AND lease_expires_at_utc > $now;
                """;
            var now = _timeProvider.GetUtcNow();
            RefreshCommandSafety(connection, transaction);
            if (GetHostSession(connection, transaction, hostId) != acknowledgement.SessionId)
            {
                transaction.Commit();
                return false;
            }
            command.Parameters.AddWithValue("$status", acknowledgement.Succeeded ? "Acknowledged" : "Failed");
            command.Parameters.AddWithValue("$acknowledged", Format(now));
            command.Parameters.AddWithValue("$now", Format(now));
            command.Parameters.AddWithValue("$succeeded", acknowledgement.Succeeded ? 1 : 0);
            command.Parameters.AddWithValue("$result", (object?)NormalizeResult(acknowledgement.Result) ?? DBNull.Value);
            command.Parameters.AddWithValue("$hostId", hostId);
            command.Parameters.AddWithValue("$id", commandId);
            command.Parameters.AddWithValue("$token", acknowledgement.LeaseToken);
            if (command.ExecuteNonQuery() != 1)
            {
                transaction.Commit();
                return false;
            }
            if (NormalizeResult(acknowledgement.Result) is { } result)
                InsertHostMessage(connection, transaction,
                    new HostMessage("ack-" + commandId, hostId, result, now, commandId));
            transaction.Commit();
            return true;
        }
    }

    public HostMessage SaveHostMessage(HostMessage message)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            InsertHostMessage(connection, transaction, message);
            using var select = connection.CreateCommand();
            select.Transaction = transaction;
            select.CommandText = "SELECT id, host_id, message, created_at_utc, command_id FROM host_messages WHERE host_id=$hostId AND id=$id;";
            select.Parameters.AddWithValue("$hostId", message.HostId);
            select.Parameters.AddWithValue("$id", message.Id);
            HostMessage saved;
            using (var reader = select.ExecuteReader())
            {
                if (!reader.Read()) throw new InvalidOperationException("Message could not be stored.");
                saved = ReadHostMessage(reader);
            }
            if (saved.Message != message.Message || saved.CommandId != message.CommandId)
                throw new InvalidOperationException("Message id already exists with different content.");
            transaction.Commit();
            return saved;
        }
    }

    public void AppendOutput(string kind, string id, IReadOnlyList<OutputLineRequest> lines)
    {
        if (kind is not ("host" or "service")) throw new ArgumentException("Unknown output kind.");
        var valid = LatestOutput.Validate(lines);
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO latest_output(kind, owner_id, stream, text, recorded_at_utc) VALUES($kind,$id,$stream,$text,$now);";
            insert.Parameters.AddWithValue("$kind", kind);
            insert.Parameters.AddWithValue("$id", id);
            var stream = insert.Parameters.Add("$stream", SqliteType.Text);
            var text = insert.Parameters.Add("$text", SqliteType.Text);
            insert.Parameters.AddWithValue("$now", Format(_timeProvider.GetUtcNow()));
            foreach (var line in valid)
            {
                stream.Value = line.Stream;
                text.Value = line.Text;
                insert.ExecuteNonQuery();
            }
            using var trim = connection.CreateCommand();
            trim.Transaction = transaction;
            trim.CommandText = """
                DELETE FROM latest_output WHERE kind=$kind AND owner_id=$id AND sequence < COALESCE(
                    (SELECT sequence FROM latest_output WHERE kind=$kind AND owner_id=$id
                     ORDER BY sequence DESC LIMIT 1 OFFSET 499), 0);
                """;
            trim.Parameters.AddWithValue("$kind", kind);
            trim.Parameters.AddWithValue("$id", id);
            trim.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    public IReadOnlyList<OutputLine> GetOutput(string kind, string id, int limit = LatestOutput.Capacity)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT sequence, stream, text, recorded_at_utc FROM
                    (SELECT sequence, stream, text, recorded_at_utc FROM latest_output
                     WHERE kind=$kind AND owner_id=$id ORDER BY sequence DESC LIMIT $limit)
                ORDER BY sequence;
                """;
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, LatestOutput.Capacity));
            using var reader = command.ExecuteReader();
            var result = new List<OutputLine>();
            while (reader.Read()) result.Add(new OutputLine(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), Parse(reader.GetString(3))));
            return result;
        }
    }

    private static void InsertHostMessage(SqliteConnection connection, SqliteTransaction transaction, HostMessage message)
    {
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO host_messages (id, host_id, message, created_at_utc, command_id)
            VALUES ($id, $hostId, $message, $created, $commandId)
            ON CONFLICT(host_id, id) DO NOTHING;
            """;
        insert.Parameters.AddWithValue("$id", message.Id);
        insert.Parameters.AddWithValue("$hostId", message.HostId);
        insert.Parameters.AddWithValue("$message", message.Message);
        insert.Parameters.AddWithValue("$created", Format(message.CreatedAtUtc));
        insert.Parameters.AddWithValue("$commandId", (object?)message.CommandId ?? DBNull.Value);
        insert.ExecuteNonQuery();
    }

    public IReadOnlyList<HostMessage> GetHostMessages(string? hostId, int limit)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, host_id, message, created_at_utc, command_id FROM host_messages
                WHERE $hostId IS NULL OR host_id=$hostId
                ORDER BY created_at_utc DESC, id LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$hostId", (object?)hostId ?? DBNull.Value);
            command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
            using var reader = command.ExecuteReader();
            var messages = new List<HostMessage>();
            while (reader.Read()) messages.Add(ReadHostMessage(reader));
            return messages;
        }
    }

    private static HostMessage ReadHostMessage(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2), Parse(reader.GetString(3)),
        reader.IsDBNull(4) ? null : reader.GetString(4));

    public IReadOnlyList<HostCommand> GetCommandHistory(string hostId, int limit)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            RefreshCommandSafety(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, action, created_at_utc, status, lease_expires_at_utc,
                       acknowledged_at_utc, succeeded, result, expires_at_utc, target_session_id, input
                FROM host_commands WHERE host_id = $hostId
                ORDER BY created_at_utc DESC, id DESC LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$hostId", hostId);
            command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
            using var reader = command.ExecuteReader();
            var commands = new List<HostCommand>();
            while (reader.Read())
                commands.Add(new HostCommand(reader.GetString(0), reader.GetString(1), Parse(reader.GetString(2)),
                    reader.GetString(3), reader.IsDBNull(4) ? null : Parse(reader.GetString(4)), null,
                    reader.IsDBNull(5) ? null : Parse(reader.GetString(5)),
                    reader.IsDBNull(6) ? null : reader.GetInt32(6) != 0,
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    Parse(reader.GetString(8)), reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10)));
            return commands;
        }
    }

    public IReadOnlyList<ManagedServiceProfile> LoadManagedServices()
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, name, executable_path, arguments, working_directory, created_at_utc,
                       process_id, process_started_utc, category, auto_restart, max_restart_attempts, health_check_url,
                       force_stop, stop_timeout_seconds, environment_json, start_at_login, console_input_enabled
                FROM managed_services ORDER BY category COLLATE NOCASE, name COLLATE NOCASE;
                """;
            using var reader = command.ExecuteReader();
            var services = new List<ManagedServiceProfile>();
            while (reader.Read())
                services.Add(new ManagedServiceProfile(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), Parse(reader.GetString(5)),
                    reader.IsDBNull(6) ? null : reader.GetInt32(6),
                    reader.IsDBNull(7) ? null : Parse(reader.GetString(7)), reader.GetString(8),
                    reader.GetInt32(9) != 0, reader.GetInt32(10), reader.GetString(11),
                    reader.GetInt32(12) != 0, reader.GetInt32(13),
                    ServiceEnvironment.Normalize(JsonSerializer.Deserialize<ServiceEnvironmentVariable[]>(reader.GetString(14))),
                    reader.GetInt32(15) != 0, reader.GetInt32(16) != 0));
            return services;
        }
    }

    public void SaveManagedService(ManagedServiceProfile service)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO managed_services (
                    id, name, executable_path, arguments, working_directory, created_at_utc, process_id, process_started_utc,
                    category, auto_restart, max_restart_attempts, health_check_url, force_stop, stop_timeout_seconds, environment_json, start_at_login, console_input_enabled)
                VALUES ($id, $name, $executable, $arguments, $working, $created, $pid, $started,
                    $category, $autoRestart, $maxRestartAttempts, $healthCheckUrl, $forceStop, $stopTimeout, $environment, $startAtLogin, $consoleInput)
                ON CONFLICT(id) DO UPDATE SET name = excluded.name, executable_path = excluded.executable_path,
                    arguments = excluded.arguments, working_directory = excluded.working_directory,
                    process_id = excluded.process_id, process_started_utc = excluded.process_started_utc,
                    category = excluded.category, auto_restart = excluded.auto_restart,
                    max_restart_attempts = excluded.max_restart_attempts, health_check_url = excluded.health_check_url,
                    force_stop = excluded.force_stop, stop_timeout_seconds = excluded.stop_timeout_seconds,
                    environment_json = excluded.environment_json, start_at_login = excluded.start_at_login,
                    console_input_enabled = excluded.console_input_enabled;
                """;
            command.Parameters.AddWithValue("$id", service.Id);
            command.Parameters.AddWithValue("$name", service.Name);
            command.Parameters.AddWithValue("$executable", service.ExecutablePath);
            command.Parameters.AddWithValue("$arguments", service.Arguments);
            command.Parameters.AddWithValue("$working", service.WorkingDirectory);
            command.Parameters.AddWithValue("$created", Format(service.CreatedAtUtc));
            command.Parameters.AddWithValue("$pid", (object?)service.ProcessId ?? DBNull.Value);
            command.Parameters.AddWithValue("$started", service.ProcessStartedUtc is { } started ? Format(started) : DBNull.Value);
            command.Parameters.AddWithValue("$category", service.Category);
            command.Parameters.AddWithValue("$autoRestart", service.AutoRestart ? 1 : 0);
            command.Parameters.AddWithValue("$maxRestartAttempts", Math.Clamp(service.MaxRestartAttempts, 1, 20));
            command.Parameters.AddWithValue("$healthCheckUrl", service.HealthCheckUrl);
            command.Parameters.AddWithValue("$forceStop", service.ForceStop ? 1 : 0);
            command.Parameters.AddWithValue("$stopTimeout", Math.Clamp(service.StopTimeoutSeconds, 1, 120));
            command.Parameters.AddWithValue("$environment", JsonSerializer.Serialize(ServiceEnvironment.Normalize(service.EnvironmentVariables)));
            command.Parameters.AddWithValue("$startAtLogin", service.StartAtLogin ? 1 : 0);
            command.Parameters.AddWithValue("$consoleInput", service.ConsoleInputEnabled ? 1 : 0);
            command.ExecuteNonQuery();
        }
    }

    public void DeleteManagedService(string id)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM managed_services WHERE id = $id;";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
    }

    public void AddManagedServiceEvent(ManagedServiceEvent serviceEvent)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO managed_service_events (id, service_id, kind, message, created_at_utc)
                VALUES ($id, $serviceId, $kind, $message, $created);
                """;
            command.Parameters.AddWithValue("$id", serviceEvent.Id);
            command.Parameters.AddWithValue("$serviceId", serviceEvent.ServiceId);
            command.Parameters.AddWithValue("$kind", serviceEvent.Kind);
            command.Parameters.AddWithValue("$message", serviceEvent.Message);
            command.Parameters.AddWithValue("$created", Format(serviceEvent.CreatedAtUtc));
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<ManagedServiceEvent> GetManagedServiceEvents(string? serviceId, int limit,
        DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null)
    {
        if (fromUtc is { } from && toUtc is { } to && from >= to)
            throw new ArgumentException("Event period start must precede its end.");
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, service_id, kind, message, created_at_utc
                FROM managed_service_events
                WHERE ($serviceId IS NULL OR service_id = $serviceId)
                  AND ($from IS NULL OR created_at_utc >= $from)
                  AND ($to IS NULL OR created_at_utc < $to)
                ORDER BY created_at_utc DESC, id DESC
                LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$serviceId", (object?)serviceId ?? DBNull.Value);
            command.Parameters.AddWithValue("$from", fromUtc is { } start ? Format(start) : DBNull.Value);
            command.Parameters.AddWithValue("$to", toUtc is { } end ? Format(end) : DBNull.Value);
            command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
            using var reader = command.ExecuteReader();
            var events = new List<ManagedServiceEvent>();
            while (reader.Read())
                events.Add(new ManagedServiceEvent(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), Parse(reader.GetString(4))));
            return events;
        }
    }

    public IReadOnlyList<HeartbeatSample> GetHeartbeatHistory(string hostId, int limit)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT cpu_percent, memory_mb, requests_per_minute,
                       error_rate_percent, health, recorded_at_utc
                FROM heartbeat_history
                WHERE host_id = $hostId
                ORDER BY recorded_at_utc DESC, id DESC
                LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$hostId", hostId);
            command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));
            using var reader = command.ExecuteReader();
            var samples = new List<HeartbeatSample>();
            while (reader.Read())
            {
                samples.Add(new HeartbeatSample(
                    reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2),
                    reader.GetDouble(3), reader.GetString(4), Parse(reader.GetString(5))));
            }
            samples.Reverse();
            return samples;
        }
    }

    public StorageInfo GetStorageInfo()
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            RefreshCommandSafety(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM heartbeat_history),
                    (SELECT COUNT(*) FROM host_commands WHERE status = 'Pending');
                """;
            using var reader = command.ExecuteReader();
            reader.Read();
            return new StorageInfo("SQLite", DatabasePath, RetentionDays, reader.GetInt32(0), reader.GetInt32(1));
        }
    }

    public void Dispose()
    {
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
    }

    private void Initialize()
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using (var wal = connection.CreateCommand())
            {
                wal.CommandText = "PRAGMA journal_mode=WAL;";
                wal.ExecuteScalar();
            }

            using var versionCommand = connection.CreateCommand();
            versionCommand.CommandText = "PRAGMA user_version;";
            var version = Convert.ToInt32(versionCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (version > SchemaVersion)
                throw new InvalidOperationException($"Database schema {version} is newer than supported schema {SchemaVersion}.");

            if (version is >= 1 and < SchemaVersion)
                CreateBackup(Path.Combine(Path.GetDirectoryName(DatabasePath)!, "backups",
                    $"before-v{version}-to-v{SchemaVersion}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db"));

            if (version == 0)
                CreateSchema(connection);
            else if (version == 1)
            {
                MigrateV1ToV2(connection);
                MigrateV2ToV3(connection);
            }
            else if (version == 2)
                MigrateV2ToV3(connection);
            if (version is >= 1 and <= 3)
                MigrateV3ToV4(connection);
            if (version is >= 1 and <= 4)
                MigrateV4ToV5(connection);
            if (version is >= 1 and <= 5)
                MigrateV5ToV6(connection);
            if (version is >= 1 and <= 6)
                MigrateV6ToV7(connection);
            if (version is >= 1 and <= 7)
                MigrateV7ToV8(connection);
            if (version is >= 1 and <= 8)
                MigrateV8ToV9(connection);
            if (version is >= 1 and <= 9)
                MigrateV9ToV10(connection);
            if (version is >= 1 and <= 10)
                CreateOutputSchema(connection);
            if (version is >= 0 and <= 11)
            {
                using var transaction = connection.BeginTransaction();
                using var upgrade = connection.CreateCommand();
                upgrade.Transaction = transaction;
                upgrade.CommandText = "ALTER TABLE host_commands ADD COLUMN input TEXT NULL; ALTER TABLE managed_services ADD COLUMN console_input_enabled INTEGER NOT NULL DEFAULT 0; PRAGMA user_version=12;";
                upgrade.ExecuteNonQuery();
                transaction.Commit();
            }
            if (version <= 12)
            {
                // Older binaries must not reopen a queue containing one-shot remote commands.
                using var transaction = connection.BeginTransaction();
                using var compatibility = connection.CreateCommand();
                compatibility.Transaction = transaction;
                compatibility.CommandText = "CREATE TABLE IF NOT EXISTS remote_control_compatibility(id INTEGER PRIMARY KEY CHECK(id=1), protocol INTEGER NOT NULL); INSERT OR IGNORE INTO remote_control_compatibility VALUES(1,1); PRAGMA user_version=13;";
                compatibility.ExecuteNonQuery();
                transaction.Commit();
            }
            if (version <= 13)
            {
                // Prevent a downgrade from issuing account-protected commands without proof checks.
                using var transaction = connection.BeginTransaction();
                using var compatibility = connection.CreateCommand();
                compatibility.Transaction = transaction;
                compatibility.CommandText = "UPDATE remote_control_compatibility SET protocol=2 WHERE id=1; PRAGMA user_version=14;";
                compatibility.ExecuteNonQuery();
                transaction.Commit();
            }

            RefreshCommandSafety(connection);
            PruneExpiredRecords(connection);
        }
    }

    private static void CreateSchema(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE hosts (
                id TEXT PRIMARY KEY COLLATE NOCASE,
                name TEXT NOT NULL,
                environment TEXT NOT NULL,
                address TEXT NOT NULL,
                cpu_percent REAL NOT NULL,
                memory_mb REAL NOT NULL,
                requests_per_minute REAL NOT NULL,
                error_rate_percent REAL NOT NULL,
                uptime_seconds INTEGER NOT NULL,
                version TEXT NOT NULL,
                health TEXT NOT NULL,
                last_seen_utc TEXT NOT NULL,
                category TEXT NOT NULL DEFAULT 'Other',
                session_id TEXT NULL
            );

            CREATE TABLE heartbeat_history (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                host_id TEXT NOT NULL COLLATE NOCASE REFERENCES hosts(id) ON DELETE CASCADE,
                cpu_percent REAL NOT NULL,
                memory_mb REAL NOT NULL,
                requests_per_minute REAL NOT NULL,
                error_rate_percent REAL NOT NULL,
                health TEXT NOT NULL,
                recorded_at_utc TEXT NOT NULL
            );

            CREATE TABLE host_commands (
                id TEXT PRIMARY KEY,
                host_id TEXT NOT NULL COLLATE NOCASE REFERENCES hosts(id) ON DELETE CASCADE,
                action TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                delivered_at_utc TEXT NULL,
                status TEXT NOT NULL DEFAULT 'Pending',
                lease_expires_at_utc TEXT NULL,
                lease_token TEXT NULL,
                acknowledged_at_utc TEXT NULL,
                succeeded INTEGER NULL,
                result TEXT NULL,
                expires_at_utc TEXT NOT NULL,
                target_session_id TEXT NULL
            );

            CREATE TABLE managed_services (
                id TEXT PRIMARY KEY COLLATE NOCASE,
                name TEXT NOT NULL,
                executable_path TEXT NOT NULL,
                arguments TEXT NOT NULL,
                working_directory TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                process_id INTEGER NULL,
                process_started_utc TEXT NULL,
                category TEXT NOT NULL DEFAULT 'Other',
                auto_restart INTEGER NOT NULL DEFAULT 0,
                max_restart_attempts INTEGER NOT NULL DEFAULT 3,
                health_check_url TEXT NOT NULL DEFAULT '',
                force_stop INTEGER NOT NULL DEFAULT 0,
                stop_timeout_seconds INTEGER NOT NULL DEFAULT 3,
                environment_json TEXT NOT NULL DEFAULT '[]',
                start_at_login INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE managed_service_events (
                id TEXT PRIMARY KEY,
                service_id TEXT NOT NULL COLLATE NOCASE,
                kind TEXT NOT NULL,
                message TEXT NOT NULL,
                created_at_utc TEXT NOT NULL
            );

            CREATE INDEX ix_heartbeat_history_host_recorded
                ON heartbeat_history(host_id, recorded_at_utc DESC);
            CREATE INDEX ix_host_commands_pending
                ON host_commands(host_id, delivered_at_utc, created_at_utc);
            CREATE INDEX ix_managed_service_events_service_created
                ON managed_service_events(service_id, created_at_utc DESC);
            CREATE TABLE host_messages (
                id TEXT NOT NULL,
                host_id TEXT NOT NULL COLLATE NOCASE REFERENCES hosts(id) ON DELETE CASCADE,
                message TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                command_id TEXT NULL,
                PRIMARY KEY(host_id, id)
            );
            CREATE INDEX ix_host_messages_created ON host_messages(created_at_utc DESC);
            CREATE TABLE latest_output (
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                kind TEXT NOT NULL,
                owner_id TEXT NOT NULL COLLATE NOCASE,
                stream TEXT NOT NULL,
                text TEXT NOT NULL,
                recorded_at_utc TEXT NOT NULL
            );
            CREATE INDEX ix_latest_output_owner ON latest_output(kind, owner_id, sequence DESC);
            PRAGMA user_version = 11;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void MigrateV7ToV8(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "ALTER TABLE managed_services ADD COLUMN start_at_login INTEGER NOT NULL DEFAULT 0; PRAGMA user_version=8;";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void CreateOutputSchema(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE latest_output (
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                kind TEXT NOT NULL,
                owner_id TEXT NOT NULL COLLATE NOCASE,
                stream TEXT NOT NULL,
                text TEXT NOT NULL,
                recorded_at_utc TEXT NOT NULL
            );
            CREATE INDEX ix_latest_output_owner ON latest_output(kind, owner_id, sequence DESC);
            PRAGMA user_version = 11;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private void MigrateV9ToV10(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            ALTER TABLE hosts ADD COLUMN session_id TEXT NULL;
            ALTER TABLE host_commands ADD COLUMN expires_at_utc TEXT NOT NULL DEFAULT '';
            ALTER TABLE host_commands ADD COLUMN target_session_id TEXT NULL;
            UPDATE host_commands SET expires_at_utc = $now;
            UPDATE host_commands SET status='Expired', lease_token=NULL, lease_expires_at_utc=NULL,
                acknowledged_at_utc=$now, succeeded=0, result='Legacy command expired during migration'
                WHERE status IN ('Pending', 'Leased');
            PRAGMA user_version = 10;
            """;
        command.Parameters.AddWithValue("$now", Format(_timeProvider.GetUtcNow()));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static string? GetHostSession(SqliteConnection connection, SqliteTransaction? transaction, string hostId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT session_id FROM hosts WHERE id=$hostId;";
        command.Parameters.AddWithValue("$hostId", hostId);
        return command.ExecuteScalar() as string;
    }

    private void RefreshCommandSafety(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE host_commands SET status='Cancelled', acknowledged_at_utc=$now, succeeded=0,
                result='Host session changed', lease_token=NULL, lease_expires_at_utc=NULL
                WHERE status IN ('Pending', 'Leased') AND action IN ('stop', 'restart', 'console')
                  AND target_session_id IS NOT (SELECT session_id FROM hosts WHERE id=host_commands.host_id);
            UPDATE host_commands SET status='Expired', acknowledged_at_utc=$now, succeeded=0,
                result='Command validity expired', lease_token=NULL, lease_expires_at_utc=NULL
                WHERE expires_at_utc <= $now
                  AND (status='Pending' OR (status='Leased' AND lease_expires_at_utc <= $now));
            """;
        command.Parameters.AddWithValue("$now", Format(_timeProvider.GetUtcNow()));
        command.ExecuteNonQuery();
    }

    private static void MigrateV8ToV9(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE host_messages (
                id TEXT NOT NULL,
                host_id TEXT NOT NULL COLLATE NOCASE REFERENCES hosts(id) ON DELETE CASCADE,
                message TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                command_id TEXT NULL,
                PRIMARY KEY(host_id, id)
            );
            CREATE INDEX ix_host_messages_created ON host_messages(created_at_utc DESC);
            INSERT INTO host_messages (id, host_id, message, created_at_utc, command_id)
                SELECT 'ack-' || id, host_id, result, acknowledged_at_utc, id
                FROM host_commands WHERE acknowledged_at_utc IS NOT NULL AND result IS NOT NULL AND trim(result) != '';
            PRAGMA user_version = 9;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void MigrateV6ToV7(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            ALTER TABLE managed_services ADD COLUMN environment_json TEXT NOT NULL DEFAULT '[]';
            PRAGMA user_version = 7;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void MigrateV5ToV6(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            ALTER TABLE managed_services ADD COLUMN force_stop INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE managed_services ADD COLUMN stop_timeout_seconds INTEGER NOT NULL DEFAULT 3;
            PRAGMA user_version = 6;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private void MigrateV1ToV2(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            ALTER TABLE host_commands ADD COLUMN status TEXT NOT NULL DEFAULT 'Pending';
            ALTER TABLE host_commands ADD COLUMN lease_expires_at_utc TEXT NULL;
            ALTER TABLE host_commands ADD COLUMN lease_token TEXT NULL;
            ALTER TABLE host_commands ADD COLUMN acknowledged_at_utc TEXT NULL;
            ALTER TABLE host_commands ADD COLUMN succeeded INTEGER NULL;
            ALTER TABLE host_commands ADD COLUMN result TEXT NULL;
            UPDATE host_commands
            SET status = CASE WHEN delivered_at_utc IS NULL THEN 'Pending' ELSE 'DeliveredLegacy' END,
                acknowledged_at_utc = delivered_at_utc,
                result = CASE WHEN delivered_at_utc IS NULL THEN NULL ELSE 'Migrated from v1; execution result was not tracked.' END;
            CREATE TABLE managed_services (
                id TEXT PRIMARY KEY COLLATE NOCASE,
                name TEXT NOT NULL,
                executable_path TEXT NOT NULL,
                arguments TEXT NOT NULL,
                working_directory TEXT NOT NULL,
                created_at_utc TEXT NOT NULL
            );
            PRAGMA user_version = 2;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void MigrateV2ToV3(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            ALTER TABLE managed_services ADD COLUMN process_id INTEGER NULL;
            ALTER TABLE managed_services ADD COLUMN process_started_utc TEXT NULL;
            PRAGMA user_version = 3;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void MigrateV3ToV4(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE managed_service_events (
                id TEXT PRIMARY KEY,
                service_id TEXT NOT NULL COLLATE NOCASE,
                kind TEXT NOT NULL,
                message TEXT NOT NULL,
                created_at_utc TEXT NOT NULL
            );
            CREATE INDEX ix_managed_service_events_service_created
                ON managed_service_events(service_id, created_at_utc DESC);
            PRAGMA user_version = 4;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void MigrateV4ToV5(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            ALTER TABLE hosts ADD COLUMN category TEXT NOT NULL DEFAULT 'Other';
            ALTER TABLE managed_services ADD COLUMN category TEXT NOT NULL DEFAULT 'Other';
            ALTER TABLE managed_services ADD COLUMN auto_restart INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE managed_services ADD COLUMN max_restart_attempts INTEGER NOT NULL DEFAULT 3;
            ALTER TABLE managed_services ADD COLUMN health_check_url TEXT NOT NULL DEFAULT '';
            PRAGMA user_version = 5;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private void PruneExpiredRecords(SqliteConnection connection)
    {
        var cutoff = Format(_timeProvider.GetUtcNow().AddDays(-RetentionDays));
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM heartbeat_history WHERE recorded_at_utc < $cutoff;
            DELETE FROM host_commands
            WHERE acknowledged_at_utc IS NOT NULL AND acknowledged_at_utc < $cutoff;
            DELETE FROM managed_service_events WHERE created_at_utc < $cutoff;
            DELETE FROM host_messages WHERE created_at_utc < $cutoff;
            """;
        command.Parameters.AddWithValue("$cutoff", cutoff);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        command.ExecuteNonQuery();
        return connection;
    }

    private static HostSnapshot ReadHost(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
        reader.GetDouble(4), reader.GetDouble(5), reader.GetDouble(6), reader.GetDouble(7),
        reader.GetInt64(8), reader.GetString(9), reader.GetString(10), Parse(reader.GetString(11)), reader.GetString(12),
        reader.IsDBNull(13) ? null : reader.GetString(13));

    private static void AddSnapshotParameters(SqliteCommand command, HostSnapshot snapshot)
    {
        command.Parameters.AddWithValue("$name", snapshot.Name);
        command.Parameters.AddWithValue("$environment", snapshot.Environment);
        command.Parameters.AddWithValue("$address", snapshot.Address);
        command.Parameters.AddWithValue("$uptime", snapshot.UptimeSeconds);
        command.Parameters.AddWithValue("$version", snapshot.Version);
        command.Parameters.AddWithValue("$category", snapshot.Category);
        command.Parameters.AddWithValue("$session", (object?)snapshot.SessionId ?? DBNull.Value);
        AddMetricParameters(command, snapshot);
    }

    private static void AddMetricParameters(SqliteCommand command, HostSnapshot snapshot)
    {
        command.Parameters.AddWithValue("$id", snapshot.Id);
        command.Parameters.AddWithValue("$cpu", snapshot.CpuPercent);
        command.Parameters.AddWithValue("$memory", snapshot.MemoryMb);
        command.Parameters.AddWithValue("$requests", snapshot.RequestsPerMinute);
        command.Parameters.AddWithValue("$errors", snapshot.ErrorRatePercent);
        command.Parameters.AddWithValue("$health", snapshot.Health);
        command.Parameters.AddWithValue("$recorded", Format(snapshot.LastSeenUtc));
    }

    private static string Format(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    private static string? NormalizeResult(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length <= 2000 ? value.Trim() : value[..2000];
}
