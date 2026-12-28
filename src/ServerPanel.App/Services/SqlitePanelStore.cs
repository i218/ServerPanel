using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed partial class SqlitePanelStore : IPanelStore
{
    private const int SchemaVersion = 15;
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
        reader.IsDBNull(13) ? null : reader.GetString(13), false,
        reader.IsDBNull(14) ? null : reader.GetString(14), reader.GetInt32(15) != 0);

    private static void AddSnapshotParameters(SqliteCommand command, HostSnapshot snapshot)
    {
        command.Parameters.AddWithValue("$name", snapshot.Name);
        command.Parameters.AddWithValue("$environment", snapshot.Environment);
        command.Parameters.AddWithValue("$address", snapshot.Address);
        command.Parameters.AddWithValue("$uptime", snapshot.UptimeSeconds);
        command.Parameters.AddWithValue("$version", snapshot.Version);
        command.Parameters.AddWithValue("$category", snapshot.Category);
        command.Parameters.AddWithValue("$session", (object?)snapshot.SessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("$parent", (object?)snapshot.ParentId ?? DBNull.Value);
        command.Parameters.AddWithValue("$branch", snapshot.SupportsBranchControl ? 1 : 0);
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
