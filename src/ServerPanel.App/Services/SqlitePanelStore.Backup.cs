using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed partial class SqlitePanelStore
{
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
}
