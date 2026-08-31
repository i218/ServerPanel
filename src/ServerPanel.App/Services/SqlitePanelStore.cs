using System.Globalization;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed class SqlitePanelStore : IPanelStore
{
    private const int SchemaVersion = 1;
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

        Initialize();
        _nextPruneUtc = _timeProvider.GetUtcNow().AddDays(1);
    }

    public string DatabasePath { get; }
    public int RetentionDays { get; }

    public IReadOnlyList<HostSnapshot> LoadHosts()
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, name, environment, address, cpu_percent, memory_mb,
                       requests_per_minute, error_rate_percent, uptime_seconds,
                       version, health, last_seen_utc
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
                        version, health, last_seen_utc)
                    VALUES (
                        $id, $name, $environment, $address, $cpu, $memory,
                        $requests, $errors, $uptime, $version, $health, $recorded)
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
                        last_seen_utc = excluded.last_seen_utc;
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
                INSERT INTO host_commands (id, host_id, action, created_at_utc)
                VALUES ($id, $hostId, $action, $created);
                """;
            command.Parameters.AddWithValue("$id", hostCommand.Id);
            command.Parameters.AddWithValue("$hostId", hostId);
            command.Parameters.AddWithValue("$action", hostCommand.Action);
            command.Parameters.AddWithValue("$created", Format(hostCommand.CreatedAtUtc));
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<HostCommand> DequeueCommands(string hostId)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            var commands = new List<HostCommand>();
            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT id, action, created_at_utc
                    FROM host_commands
                    WHERE host_id = $hostId AND delivered_at_utc IS NULL
                    ORDER BY created_at_utc, id
                    LIMIT 100;
                    """;
                select.Parameters.AddWithValue("$hostId", hostId);
                using var reader = select.ExecuteReader();
                while (reader.Read())
                    commands.Add(new HostCommand(reader.GetString(0), reader.GetString(1), Parse(reader.GetString(2))));
            }

            if (commands.Count > 0)
            {
                using var markDelivered = connection.CreateCommand();
                markDelivered.Transaction = transaction;
                markDelivered.CommandText = """
                    UPDATE host_commands
                    SET delivered_at_utc = $delivered
                    WHERE id = $id AND delivered_at_utc IS NULL;
                    """;
                var deliveredParameter = markDelivered.Parameters.Add("$delivered", SqliteType.Text);
                var idParameter = markDelivered.Parameters.Add("$id", SqliteType.Text);
                deliveredParameter.Value = Format(_timeProvider.GetUtcNow());
                foreach (var command in commands)
                {
                    idParameter.Value = command.Id;
                    markDelivered.ExecuteNonQuery();
                }
            }

            transaction.Commit();
            return commands;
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
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM heartbeat_history),
                    (SELECT COUNT(*) FROM host_commands WHERE delivered_at_utc IS NULL);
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

            if (version == 0)
                CreateSchema(connection);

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
                last_seen_utc TEXT NOT NULL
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
                delivered_at_utc TEXT NULL
            );

            CREATE INDEX ix_heartbeat_history_host_recorded
                ON heartbeat_history(host_id, recorded_at_utc DESC);
            CREATE INDEX ix_host_commands_pending
                ON host_commands(host_id, delivered_at_utc, created_at_utc);
            PRAGMA user_version = 1;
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
            WHERE delivered_at_utc IS NOT NULL AND delivered_at_utc < $cutoff;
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
        reader.GetInt64(8), reader.GetString(9), reader.GetString(10), Parse(reader.GetString(11)));

    private static void AddSnapshotParameters(SqliteCommand command, HostSnapshot snapshot)
    {
        command.Parameters.AddWithValue("$name", snapshot.Name);
        command.Parameters.AddWithValue("$environment", snapshot.Environment);
        command.Parameters.AddWithValue("$address", snapshot.Address);
        command.Parameters.AddWithValue("$uptime", snapshot.UptimeSeconds);
        command.Parameters.AddWithValue("$version", snapshot.Version);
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
}
