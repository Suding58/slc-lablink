using System.Text.Json;
using Classroom.Client;
using Microsoft.Data.Sqlite;

namespace Classroom.Student;

internal sealed class Outbox : IDisposable
{
    private readonly SqliteConnection connection;

    public Outbox(string folder)
    {
        Directory.CreateDirectory(folder);
        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(folder, "outbox.sqlite"), DefaultTimeout = 5 }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS outbox (
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                id TEXT NOT NULL UNIQUE,
                payload TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS rejected_outbox (
                id TEXT PRIMARY KEY, payload TEXT NOT NULL, rejected_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
            );
            """;
        command.ExecuteNonQuery();
    }

    public void Enqueue(Activity activity)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO outbox(id,payload) VALUES ($id,$payload)";
        command.Parameters.AddWithValue("$id", activity.Id);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(activity, Config.Json));
        command.ExecuteNonQuery();
    }

    public Activity[] Read()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM outbox ORDER BY sequence LIMIT 50";
        using var rows = command.ExecuteReader();
        var items = new List<Activity>();
        while (rows.Read())
            if (JsonSerializer.Deserialize<Activity>(rows.GetString(0), Config.Json) is { } item) items.Add(item);
        return items.ToArray();
    }

    public bool HasPending()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM outbox)";
        return (long)command.ExecuteScalar()! != 0;
    }

    public void Acknowledge(Activity[] items, string[]? rejected = null)
    {
        using var transaction = connection.BeginTransaction();
        if (rejected is { Length: > 0 })
        {
            using var archive = connection.CreateCommand();
            archive.Transaction = transaction;
            archive.CommandText = "INSERT OR IGNORE INTO rejected_outbox(id,payload) SELECT id,payload FROM outbox WHERE id=$id";
            var rejectedId = archive.Parameters.Add("$id", SqliteType.Text);
            foreach (var id in rejected)
            {
                rejectedId.Value = id;
                archive.ExecuteNonQuery();
            }
            archive.Parameters.Clear();
            archive.CommandText = "DELETE FROM rejected_outbox WHERE rowid NOT IN (SELECT rowid FROM rejected_outbox ORDER BY rowid DESC LIMIT 500)";
            archive.ExecuteNonQuery();
        }
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM outbox WHERE id=$id";
        var parameter = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var item in items)
        {
            parameter.Value = item.Id;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void Dispose() => connection.Dispose();
}
