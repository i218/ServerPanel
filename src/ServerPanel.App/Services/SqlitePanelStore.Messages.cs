using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed partial class SqlitePanelStore
{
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
}
