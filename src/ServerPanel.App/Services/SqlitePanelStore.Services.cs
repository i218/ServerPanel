using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed partial class SqlitePanelStore
{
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
}
