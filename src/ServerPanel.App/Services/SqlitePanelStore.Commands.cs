using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed partial class SqlitePanelStore
{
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
                WHERE status IN ('Pending', 'Leased') AND action IN ('stop', 'restart', 'console', 'start-tree', 'stop-tree', 'restart-tree')
                  AND target_session_id IS NOT (SELECT session_id FROM hosts WHERE id=host_commands.host_id);
            UPDATE host_commands SET status='Expired', acknowledged_at_utc=$now, succeeded=0,
                result='Command validity expired', lease_token=NULL, lease_expires_at_utc=NULL
                WHERE expires_at_utc <= $now
                  AND (status='Pending' OR (status='Leased' AND lease_expires_at_utc <= $now));
            """;
        command.Parameters.AddWithValue("$now", Format(_timeProvider.GetUtcNow()));
        command.ExecuteNonQuery();
    }
}
