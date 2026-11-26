using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.Connection;

namespace ServerPanel.RemoteControl;

public sealed class ControlConflictException : Exception;
public sealed class ControlCapacityException : Exception;

/// <summary>Durable admission and tombstones. Never deletes IDs or retries an execution claim.</summary>
public sealed class ControlJournal
{
    private readonly string _connection;
    private readonly Guid _instanceId;
    public ControlJournal(string path, Guid instanceId)
    {
        if (!Path.IsPathFullyQualified(path) || instanceId == Guid.Empty) throw new ArgumentException("An absolute journal path and installation UUID are required.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _instanceId = instanceId;
        _connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var schema = db.CreateCommand();
        schema.Transaction = transaction;
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS control_identity(id TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS control_requests(
              id TEXT PRIMARY KEY, payload TEXT NOT NULL, status TEXT NOT NULL, code TEXT NOT NULL,
              updated TEXT NOT NULL, source TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_control_status ON control_requests(status);
            CREATE TABLE IF NOT EXISTS control_signed_results(id TEXT PRIMARY KEY,json TEXT NOT NULL);
            INSERT INTO control_identity(id) SELECT $instance WHERE NOT EXISTS(SELECT 1 FROM control_identity);
            SELECT id FROM control_identity;
            """;
        schema.Parameters.AddWithValue("$instance", instanceId.ToString());
        if ((string?)schema.ExecuteScalar() != instanceId.ToString()) throw new InvalidOperationException("Control journal belongs to another installation.");
        transaction.Commit();
    }
    private SqliteConnection Open() { var db = new SqliteConnection(_connection); db.Open(); return db; }
    private static string Payload(ControlRequest request) => JsonSerializer.Serialize(request);
    private static ControlResult? Read(SqliteConnection db, SqliteTransaction? transaction, Guid id)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT payload,status,code,updated FROM control_requests WHERE id=$id";
        command.Parameters.AddWithValue("$id", id.ToString());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var result = new ControlResult(JsonSerializer.Deserialize<ControlRequest>(reader.GetString(0))!, reader.GetString(1), reader.GetString(2),
            DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture));
        reader.Dispose();
        using var signed = db.CreateCommand(); signed.Transaction = transaction;
        signed.CommandText = "SELECT json FROM control_signed_results WHERE id=$id"; signed.Parameters.AddWithValue("$id", id.ToString());
        if (signed.ExecuteScalar() is string json && JsonSerializer.Deserialize<ControlResult>(json) is { } confirmed &&
            confirmed.Request == result.Request && confirmed.Status == result.Status) return confirmed;
        return result;
    }
    public ControlResult? Get(Guid id) { using var db = Open(); return Read(db, null, id); }
    public ControlResult Accept(ControlRequest request, string source, DateTimeOffset now)
    {
        if (!ControlProtocol.Valid(request) || request.InstanceId != _instanceId) throw new ArgumentException("Invalid control request.");
        using var db = Open();
        using var transaction = db.BeginTransaction();
        var existing = Read(db, transaction, request.RequestId);
        if (existing is not null)
        {
            if (Payload(existing.Request) != Payload(request)) throw new ControlConflictException();
            return existing;
        }
        if (request.ExpiresAtUtc > now.AddSeconds(60)) throw new ArgumentException("Command lifetime must not exceed 60 seconds.");
        using var insert = db.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "SELECT count(*) FROM control_requests";
        if (Convert.ToInt64(insert.ExecuteScalar()) >= 100_000) throw new ControlCapacityException();
        var expired = request.ExpiresAtUtc <= now;
        var result = new ControlResult(request, expired ? "Expired" : "Queued", expired ? "validity-expired" : "accepted", now);
        insert.CommandText = "INSERT INTO control_requests VALUES($id,$payload,$status,$code,$updated,$source)";
        insert.Parameters.AddWithValue("$id", request.RequestId.ToString());
        insert.Parameters.AddWithValue("$payload", Payload(request));
        insert.Parameters.AddWithValue("$status", result.Status);
        insert.Parameters.AddWithValue("$code", result.Code);
        insert.Parameters.AddWithValue("$updated", now.ToString("O"));
        insert.Parameters.AddWithValue("$source", source);
        insert.ExecuteNonQuery();
        transaction.Commit();
        return result;
    }
    public ControlResult? Transition(Guid id, string expected, string status, string code, DateTimeOffset now)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE control_requests SET status=$status,code=$code,updated=$updated WHERE id=$id AND status=$expected";
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$expected", expected);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$code", code);
        command.Parameters.AddWithValue("$updated", now.ToString("O"));
        return command.ExecuteNonQuery() == 1 ? Get(id) : null;
    }
    public ControlResult[] Pending(int limit = 16)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id FROM control_requests WHERE status IN ('Queued','Dispatched','Executing','HostQueued','HostIssued') ORDER BY CASE WHEN status='Queued' THEN 0 ELSE 1 END,rowid LIMIT $limit";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 128));
        var ids = new List<Guid>();
        using (var reader = command.ExecuteReader()) while (reader.Read()) ids.Add(Guid.Parse(reader.GetString(0)));
        return ids.Select(id => Get(id)!).ToArray();
    }
    public void RecoverInterrupted(DateTimeOffset now)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE control_requests SET status='Indeterminate',code='panel-interrupted-after-claim',updated=$now WHERE status='Executing'";
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.ExecuteNonQuery();
    }
    public void ApplyAgentResult(ControlResult result, DateTimeOffset now)
    {
        var existing = Get(result.Request.RequestId) ?? throw new ArgumentException("Unknown command result.");
        if (Payload(existing.Request) != Payload(result.Request)) throw new ControlConflictException();
        if (result.Confirmation is not null)
        {
            if (!(ControlProtocol.Terminal(result.Status) || result.Status is "Queued" or "Executing" or "HostQueued" or "HostIssued")) throw new ArgumentException("Invalid signed status.");
            using var db = Open(); using var transaction = db.BeginTransaction();
            var current = Read(db, transaction, result.Request.RequestId)!;
            if (ControlProtocol.Terminal(current.Status) && current.Status != result.Status) throw new ControlConflictException();
            using var signed = db.CreateCommand(); signed.Transaction = transaction;
            signed.CommandText = "UPDATE control_requests SET status=$status,code=$code,updated=$time WHERE id=$id; INSERT INTO control_signed_results VALUES($id,$json) ON CONFLICT(id) DO UPDATE SET json=excluded.json";
            signed.Parameters.AddWithValue("$id", result.Request.RequestId.ToString()); signed.Parameters.AddWithValue("$status", result.Status);
            signed.Parameters.AddWithValue("$code", result.Code); signed.Parameters.AddWithValue("$time", result.UpdatedAtUtc.ToString("O"));
            signed.Parameters.AddWithValue("$json", JsonSerializer.Serialize(result)); signed.ExecuteNonQuery(); transaction.Commit(); return;
        }
        if (ControlProtocol.Terminal(existing.Status)) return;
        if (!(ControlProtocol.Terminal(result.Status) || result.Status is "Queued" or "Executing" or "HostQueued" or "HostIssued")) throw new ArgumentException("Invalid command status.");
        var code = result.Status switch { "Succeeded" => "completed", "Failed" => "execution-failed", "Rejected" => "target-rejected",
            "Expired" => "validity-expired", "Indeterminate" => "panel-interrupted-after-claim", _ => "awaiting-panel-result" };
        var status = result.Status is "HostQueued" or "HostIssued" ? "Executing" : result.Status == "Queued" ? "Dispatched" : result.Status;
        Transition(existing.Request.RequestId, existing.Status, status, code, now);
    }
}
