using Classroom.Client;
using Microsoft.Data.Sqlite;

namespace Classroom.Server;

sealed record RememberedStation(string? Address, string? Name, DateTimeOffset? LastSeen, string? Version, string? Build);

sealed class ActivityStore
{
    private readonly string connectionString;
    private readonly object writer = new();

    public ActivityStore(School school)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(school.Data)!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = school.Data, DefaultTimeout = 5 }.ToString();
        using var connection = Open();
        Execute(connection, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS sessions (
                id TEXT PRIMARY KEY, device TEXT NOT NULL, student TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS current_sessions (
                device TEXT PRIMARY KEY, student TEXT NOT NULL UNIQUE, id TEXT NOT NULL UNIQUE
            );
            CREATE TABLE IF NOT EXISTS verified_students (
                student TEXT PRIMARY KEY, expires INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS activity (
                device TEXT NOT NULL, id TEXT NOT NULL, type TEXT NOT NULL, value TEXT,
                student TEXT, occurred INTEGER NOT NULL, teacher_control INTEGER NOT NULL,
                PRIMARY KEY (device,id)
            );
            CREATE INDEX IF NOT EXISTS activity_time ON activity(occurred DESC);
            CREATE INDEX IF NOT EXISTS activity_student_time ON activity(student,occurred DESC);
            CREATE INDEX IF NOT EXISTS activity_device_time ON activity(device,occurred DESC);
            CREATE TABLE IF NOT EXISTS chat_messages (
                id INTEGER PRIMARY KEY, device TEXT NOT NULL, student TEXT,
                message TEXT NOT NULL, occurred INTEGER NOT NULL, from_administrator INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS chat_device ON chat_messages(device, id DESC);
            """);
        using var migration = connection.BeginTransaction();
        using var exists = Command(connection, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='connected_stations'", migration);
        if (exists.ExecuteScalar() is null)
        {
            using var add = Command(connection, """
                CREATE TABLE connected_stations (device TEXT PRIMARY KEY, address TEXT, name TEXT, last_seen INTEGER,
                    app_version TEXT, lan_build TEXT);
                INSERT INTO connected_stations (device)
                SELECT device FROM activity GROUP BY device;
                """, migration);
            add.ExecuteNonQuery();
        }
        else
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var info = Command(connection, "PRAGMA table_info(connected_stations)", migration))
            using (var rows = info.ExecuteReader())
                while (rows.Read()) columns.Add(rows.GetString(1));
            foreach (var name in new[] { "address", "name", "app_version", "lan_build" })
            {
                if (columns.Contains(name)) continue;
                using var add = Command(connection, $"ALTER TABLE connected_stations ADD COLUMN {name} TEXT", migration);
                add.ExecuteNonQuery();
            }
            if (!columns.Contains("last_seen"))
            {
                using var add = Command(connection, "ALTER TABLE connected_stations ADD COLUMN last_seen INTEGER", migration);
                add.ExecuteNonQuery();
            }
        }
        migration.Commit();
    }

    public Dictionary<string, RememberedStation> RememberedStations()
    {
        using var connection = Open();
        using var command = Command(connection, "SELECT device,address,name,last_seen,app_version,lan_build FROM connected_stations");
        using var rows = command.ExecuteReader();
        var devices = new Dictionary<string, RememberedStation>(StringComparer.Ordinal);
        while (rows.Read())
            devices.Add(rows.GetString(0), new(rows.IsDBNull(1) ? null : rows.GetString(1),
                rows.IsDBNull(2) ? null : rows.GetString(2),
                rows.IsDBNull(3) ? null : DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(3)),
                rows.IsDBNull(4) ? null : rows.GetString(4), rows.IsDBNull(5) ? null : rows.GetString(5)));
        return devices;
    }

    public void RememberStation(string device, RememberedStation station)
    {
        lock (writer)
        {
            using var connection = Open();
            using var command = Command(connection, """
                INSERT INTO connected_stations (device,address,name,last_seen,app_version,lan_build)
                VALUES ($device,$address,$name,$seen,$version,$build)
                ON CONFLICT(device) DO UPDATE SET address=excluded.address,name=excluded.name,last_seen=excluded.last_seen,
                    app_version=excluded.app_version,lan_build=excluded.lan_build
                """);
            command.Parameters.AddWithValue("$device", device);
            command.Parameters.AddWithValue("$address", (object?)station.Address ?? DBNull.Value);
            command.Parameters.AddWithValue("$name", (object?)station.Name ?? DBNull.Value);
            command.Parameters.AddWithValue("$seen", (object?)station.LastSeen?.ToUnixTimeMilliseconds() ?? DBNull.Value);
            command.Parameters.AddWithValue("$version", (object?)station.Version ?? DBNull.Value);
            command.Parameters.AddWithValue("$build", (object?)station.Build ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
    }

    public void ForgetStation(string device)
    {
        lock (writer)
        {
            using var connection = Open();
            using var command = Command(connection, """
                DELETE FROM current_sessions WHERE device=$device;
                DELETE FROM connected_stations WHERE device=$device;
                """);
            command.Parameters.AddWithValue("$device", device);
            command.ExecuteNonQuery();
        }
    }

    public void AddChat(ChatItem item)
    {
        lock (writer)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            using var command = Command(connection, """
                INSERT INTO chat_messages (device,student,message,occurred,from_administrator)
                VALUES ($device,$student,$message,$occurred,$sender);
                DELETE FROM chat_messages WHERE device=$device AND id <
                    (SELECT id FROM chat_messages WHERE device=$device ORDER BY id DESC LIMIT 1 OFFSET 499);
                """, transaction);
            command.Parameters.AddWithValue("$device", item.Device);
            command.Parameters.AddWithValue("$student", (object?)item.Student ?? DBNull.Value);
            command.Parameters.AddWithValue("$message", item.Message);
            command.Parameters.AddWithValue("$occurred", item.Occurred.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$sender", item.FromAdministrator);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    public ChatItem[] Chat(string? device)
    {
        using var connection = Open();
        using var command = Command(connection, device is null
            ? "SELECT device,student,message,occurred,from_administrator,id FROM chat_messages ORDER BY id DESC LIMIT 60"
            : "SELECT device,student,message,occurred,from_administrator,id FROM chat_messages WHERE device=$device ORDER BY id DESC LIMIT 200");
        if (device is not null) command.Parameters.AddWithValue("$device", device);
        using var rows = command.ExecuteReader();
        var items = new List<ChatItem>();
        while (rows.Read())
            items.Add(ReadChat(rows));
        items.Reverse();
        return items.ToArray();
    }

    public ConversationDigest[] Conversations(Dictionary<string, long> seen)
    {
        using var connection = Open();
        using var command = Command(connection, """
            WITH cursor(device, seen) AS (SELECT key, value FROM json_each($seen)),
                 last_messages AS (SELECT device, MAX(id) AS id FROM chat_messages GROUP BY device)
            SELECT m.device,m.student,m.message,m.occurred,m.from_administrator,m.id,
                (SELECT COUNT(*) FROM chat_messages AS incoming
                 WHERE incoming.device=m.device AND incoming.id > COALESCE(cursor.seen,0) AND incoming.from_administrator=0)
            FROM last_messages JOIN chat_messages AS m ON m.id=last_messages.id
            LEFT JOIN cursor ON cursor.device=m.device ORDER BY m.id DESC
            """);
        command.Parameters.AddWithValue("$seen", System.Text.Json.JsonSerializer.Serialize(seen));
        using var rows = command.ExecuteReader();
        var results = new List<ConversationDigest>();
        while (rows.Read()) results.Add(new(ReadChat(rows), rows.GetInt32(6)));
        return results.ToArray();
    }

    private static ChatItem ReadChat(SqliteDataReader rows) =>
        new(rows.GetString(0), rows.IsDBNull(1) ? null : rows.GetString(1), rows.GetString(2),
            DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(3)), rows.GetBoolean(4), rows.GetInt64(5));

    public bool HasVerifiedStudent(string id, DateTimeOffset now)
    {
        using var connection = Open();
        using var command = Command(connection, "SELECT 1 FROM verified_students WHERE student=$id AND expires > $now");
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        return command.ExecuteScalar() is not null;
    }

    public void RememberVerifiedStudent(string id, DateTimeOffset now, TimeSpan validity)
    {
        lock (writer)
        {
            using var connection = Open();
            using var command = Command(connection, """
                DELETE FROM verified_students WHERE expires <= $now;
                INSERT INTO verified_students (student,expires) VALUES ($id,$expires)
                ON CONFLICT(student) DO UPDATE SET expires=excluded.expires;
                """);
            command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$expires", (now + validity).ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
        }
    }

    public void ForgetVerifiedStudent(string id)
    {
        lock (writer)
        {
            using var connection = Open();
            using var command = Command(connection, "DELETE FROM verified_students WHERE student=$id");
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
    }

    public StudentSession SignIn(string device, string student)
    {
        lock (writer)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var id = Guid.NewGuid().ToString("N");
            using var add = Command(connection, "INSERT INTO sessions VALUES ($id, $device, $student)", transaction);
            add.Parameters.AddWithValue("$id", id);
            add.Parameters.AddWithValue("$device", device);
            add.Parameters.AddWithValue("$student", student);
            add.ExecuteNonQuery();
            // Supersede either previous owner atomically, without deleting history needed by offline logs.
            using var claim = Command(connection, """
                INSERT OR REPLACE INTO current_sessions (device,student,id) VALUES ($device,$student,$id)
                """, transaction);
            claim.Parameters.AddWithValue("$device", device);
            claim.Parameters.AddWithValue("$student", student);
            claim.Parameters.AddWithValue("$id", id);
            claim.ExecuteNonQuery();
            Insert(connection, transaction, device,
                new Activity(id, "login", null, id, DateTimeOffset.UtcNow), student);
            transaction.Commit();
            return new StudentSession(id, student);
        }
    }

    public Dictionary<string, StudentSession> CurrentSessions()
    {
        using var connection = Open();
        using var command = Command(connection, "SELECT device,id,student FROM current_sessions");
        using var rows = command.ExecuteReader();
        var result = new Dictionary<string, StudentSession>(StringComparer.Ordinal);
        while (rows.Read()) result.Add(rows.GetString(0), new(rows.GetString(1), rows.GetString(2)));
        return result;
    }

    public void SignOut(string device, string session)
    {
        lock (writer)
        {
            using var connection = Open();
            using var command = Command(connection, "DELETE FROM current_sessions WHERE device=$device AND id=$id");
            command.Parameters.AddWithValue("$device", device);
            command.Parameters.AddWithValue("$id", session);
            command.ExecuteNonQuery();
        }
    }

    public bool Append(string device, Activity[] items)
    {
        if (items.Length is < 1 or > 100 || items.Any(x => x is null || !Valid(x))) return false;
        lock (writer)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var students = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                string? student = null;
                if (item.SessionId is { } id && !students.TryGetValue(id, out student))
                {
                    student = Resolve(connection, transaction, device, id);
                    if (student is null) return false;
                    students[id] = student;
                }
                Insert(connection, transaction, device, item, student);
            }
            transaction.Commit();
            return true;
        }
    }

    public ActivityReceipt Import(string device, Activity[] items)
    {
        lock (writer)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var sessions = new Dictionary<string, string?>(StringComparer.Ordinal);
            var saved = new List<string>();
            var rejected = new List<string>();
            foreach (var item in items)
            {
                if (item?.Id is not { } id || !Guid.TryParseExact(id, "N", out _)) continue;
                if (!Valid(item)) { rejected.Add(id); continue; }
                string? student = null;
                if (item.SessionId is { } session && !sessions.TryGetValue(session, out student))
                    sessions[session] = student = Resolve(connection, transaction, device, session);
                Insert(connection, transaction, device, item, student);
                saved.Add(id);
            }
            transaction.Commit();
            return new(saved.ToArray(), rejected.ToArray());
        }
    }

    public HistoryItem[] Query(string? device, string? student, string? type, DateTimeOffset? since, DateTimeOffset? until)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT id,device,type,value,student,occurred,teacher_control
            FROM activity
            WHERE ($device IS NULL OR device = $device)
              AND ($student IS NULL OR student = $student)
              AND ($type IS NULL OR type = $type OR ($type = 'usage' AND type <> 'runtime')
                   OR ($type = 'errors' AND type = 'runtime' AND value = 'previous_run_interrupted'))
              AND ($since IS NULL OR occurred >= $since)
              AND ($until IS NULL OR occurred <= $until)
            ORDER BY occurred DESC,rowid DESC LIMIT 500
            """);
        command.Parameters.AddWithValue("$device", (object?)device ?? DBNull.Value);
        command.Parameters.AddWithValue("$student", (object?)student ?? DBNull.Value);
        command.Parameters.AddWithValue("$type", (object?)type ?? DBNull.Value);
        command.Parameters.AddWithValue("$since", (object?)since?.ToUnixTimeMilliseconds() ?? DBNull.Value);
        command.Parameters.AddWithValue("$until", (object?)until?.ToUnixTimeMilliseconds() ?? DBNull.Value);
        using var rows = command.ExecuteReader();
        var result = new List<HistoryItem>();
        while (rows.Read())
            result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2),
                rows.IsDBNull(3) ? null : rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4),
                DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(5)), rows.GetBoolean(6)));
        return result.ToArray();
    }

    private static bool Valid(Activity entry)
    {
        if (!Guid.TryParseExact(entry.Id, "N", out _) ||
            (entry.SessionId is not null && !Guid.TryParseExact(entry.SessionId, "N", out _)) ||
            entry.Occurred.Year < 2020 || entry.Occurred > DateTimeOffset.UtcNow.AddMinutes(10)) return false;
        return entry.Type switch
        {
            "web" => entry.Value is { Length: <= 253 } host &&
                Uri.CheckHostName(host) != UriHostNameType.Unknown && !host.Any(char.IsControl),
            "app" => entry.Value is { Length: > 0 and <= 120 } app && !app.Any(char.IsControl),
            "logout" or "guest_login" => entry.Value is null,
            "runtime" => entry.Value is "agent_started" or "previous_run_interrupted" or "windows_lock" or "windows_unlock",
            _ => false
        };
    }

    private static string? Resolve(SqliteConnection connection, SqliteTransaction? transaction, string device, string session)
    {
        using var select = Command(connection, "SELECT student FROM sessions WHERE id=$id AND device=$device", transaction);
        select.Parameters.AddWithValue("$id", session);
        select.Parameters.AddWithValue("$device", device);
        return (string?)select.ExecuteScalar();
    }

    private static void Insert(SqliteConnection connection, SqliteTransaction transaction, string device,
        Activity item, string? student)
    {
        using var insert = Command(connection, """
            INSERT INTO activity VALUES ($device,$id,$type,$value,$student,$time,$control)
            ON CONFLICT(device,id) DO NOTHING
            """, transaction);
        insert.Parameters.AddWithValue("$device", device);
        insert.Parameters.AddWithValue("$id", item.Id);
        insert.Parameters.AddWithValue("$type", item.Type);
        insert.Parameters.AddWithValue("$value", (object?)item.Value ?? DBNull.Value);
        insert.Parameters.AddWithValue("$student", (object?)student ?? DBNull.Value);
        insert.Parameters.AddWithValue("$time", item.Occurred.ToUnixTimeMilliseconds());
        insert.Parameters.AddWithValue("$control", item.TeacherControl ? 1 : 0);
        insert.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = Command(connection, sql);
        command.ExecuteNonQuery();
    }
}
