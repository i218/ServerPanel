using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed partial class SqlitePanelStore
{
    public IReadOnlyList<HostSnapshot> LoadHosts()
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, name, environment, address, cpu_percent, memory_mb,
                       requests_per_minute, error_rate_percent, uptime_seconds,
                       version, health, last_seen_utc, category, session_id, parent_id, supports_branch_control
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
                        version, health, last_seen_utc, category, session_id, parent_id, supports_branch_control)
                    VALUES (
                        $id, $name, $environment, $address, $cpu, $memory,
                        $requests, $errors, $uptime, $version, $health, $recorded, $category, $session, $parent, $branch)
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
                        session_id = excluded.session_id,
                        parent_id = excluded.parent_id,
                        supports_branch_control = excluded.supports_branch_control;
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
}
