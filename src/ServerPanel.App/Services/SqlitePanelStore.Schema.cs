using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed partial class SqlitePanelStore
{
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

            if (version <= 14)
            {
                using var transaction = connection.BeginTransaction();
                using var hierarchy = connection.CreateCommand(); hierarchy.Transaction = transaction;
                hierarchy.CommandText = "ALTER TABLE hosts ADD COLUMN parent_id TEXT NULL; ALTER TABLE hosts ADD COLUMN supports_branch_control INTEGER NOT NULL DEFAULT 0; PRAGMA user_version=15;";
                hierarchy.ExecuteNonQuery(); transaction.Commit();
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
}
