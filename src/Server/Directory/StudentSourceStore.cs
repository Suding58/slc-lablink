using System.Text;
using System.Text.Json;
using Classroom.Client;
using Microsoft.Data.Sqlite;
using Microsoft.VisualBasic.FileIO;

namespace Classroom.Server;

internal sealed class StudentSourceStore
{
    internal const int MaxBytes = 8 * 1024 * 1024;
    private const int MaxStudents = 20_000;
    private const string FileName = "student-directory.json";
    private static readonly string[] Fields = ["studentCode", "prefix", "firstName", "lastName", "classroom"];

    internal sealed record Configuration(string Mode, string Endpoint, string? ApiKey, StudentDirectoryEntry[]? Roster);
    internal sealed record Snapshot(Configuration Config, IReadOnlyDictionary<string, StudentDirectoryEntry> Roster);

    private readonly object gate = new();
    private readonly string path;
    private volatile Snapshot? current;
    public Snapshot? Current => current;

    public StudentSourceStore(string folder)
    {
        path = Path.Combine(folder, FileName);
        if (File.Exists(path))
        {
            var settings = JsonSerializer.Deserialize<Configuration>(File.ReadAllText(path), Config.Json)
                ?? throw new InvalidDataException("Student source configuration is empty.");
            current = Build(settings);
        }
    }

    public void UseApi(StudentApiSource settings, string? defaultEndpoint, string? defaultKey)
    {
        var endpoint = NormalizeEndpoint(settings.Endpoint);
        lock (gate)
        {
            var previous = current?.Config;
            var key = settings.ApiKey?.Trim();
            if (string.IsNullOrEmpty(key))
                key = (previous?.Endpoint == endpoint ? previous.ApiKey : null) ??
                    (endpoint == defaultEndpoint ? defaultKey : null);
            if (string.IsNullOrEmpty(key))
                throw new InvalidDataException("An API key is required for this endpoint.");
            Save(new("api", endpoint, StudentDirectory.ValidateKey(key), previous?.Roster));
        }
    }

    public async Task Import(string format, Stream input, CancellationToken stop)
    {
        var upload = path + "." + Guid.NewGuid().ToString("N") + ".upload";
        try
        {
            await using (var output = new FileStream(upload, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                int size = 0;
                var buffer = new byte[65536];
                for (int read; (read = await input.ReadAsync(buffer, stop)) != 0;)
                {
                    if ((size += read) > MaxBytes) throw new InvalidDataException("The roster exceeds 8 MiB.");
                    await output.WriteAsync(buffer.AsMemory(0, read), stop);
                }
            }
            var students = format switch
            {
                "json" => JsonSerializer.Deserialize<StudentDirectoryEntry[]>(File.ReadAllText(upload, StrictUtf8), Config.Json)
                    ?? throw new InvalidDataException("The JSON roster must be an array."),
                "csv" => ReadCsv(upload).ToArray(),
                "sqlite" => ReadDatabase(upload).ToArray(),
                _ => throw new InvalidDataException("Select a CSV, JSON or SQLite roster.")
            };
            if (students.Length == 0) throw new InvalidDataException("The roster is empty.");
            stop.ThrowIfCancellationRequested();
            lock (gate)
            {
                var previous = current?.Config;
                Save(new(format, previous?.Endpoint ?? "", previous?.ApiKey, students));
            }
        }
        finally { File.Delete(upload); }
    }

    private void Save(Configuration settings)
    {
        var next = Build(settings);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, Config.Json));
            File.Move(temporary, path, overwrite: true);
            current = next;
        }
        finally { File.Delete(temporary); }
    }

    private static Snapshot Build(Configuration settings)
    {
        if (settings.Mode is not ("api" or "csv" or "json" or "sqlite") ||
            settings.Endpoint is null ||
            (settings.Endpoint.Length != 0 && NormalizeEndpoint(settings.Endpoint) != settings.Endpoint) ||
            settings.Mode == "api" && (settings.Endpoint.Length == 0 || string.IsNullOrEmpty(settings.ApiKey)))
            throw new InvalidDataException("The student source configuration is invalid.");
        var roster = new Dictionary<string, StudentDirectoryEntry>(StringComparer.Ordinal);
        foreach (var student in settings.Roster ?? [])
        {
            if (roster.Count == MaxStudents || student?.Valid() != true || !roster.TryAdd(student.StudentCode!, student))
                throw new InvalidDataException("The roster contains an invalid or duplicate student code or exceeds 20,000 records.");
        }
        return new(settings, roster);
    }

    internal static string NormalizeEndpoint(string? endpoint)
    {
        if (endpoint is not { Length: > 0 and <= 2048 } || !Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0)
            throw new InvalidDataException("Provide an HTTPS endpoint without a query, fragment, or embedded credentials.");
        return uri.AbsoluteUri;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static IEnumerable<StudentDirectoryEntry> ReadCsv(string path)
    {
        using var csv = new TextFieldParser(path, StrictUtf8, detectEncoding: false) { HasFieldsEnclosedInQuotes = true };
        csv.SetDelimiters(",");
        var header = csv.ReadFields() ?? [];
        var indices = Fields.Select(name => Array.FindIndex(header, cell => string.Equals(cell.TrimStart('\uFEFF'), name,
            StringComparison.OrdinalIgnoreCase))).ToArray();
        if (header.Length != Fields.Length || indices.Contains(-1))
            throw new InvalidDataException("The CSV header must contain the five student fields.");
        for (int i = 0; !csv.EndOfData; i++)
        {
            var cells = csv.ReadFields();
            if (i == MaxStudents || cells?.Length != header.Length)
                throw new InvalidDataException("The CSV roster has an invalid row or exceeds 20,000 records.");
            yield return new(cells[indices[1]], cells[indices[2]], cells[indices[3]], cells[indices[4]], cells[indices[0]]);
        }
    }

    private static IEnumerable<StudentDirectoryEntry> ReadDatabase(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA trusted_schema=OFF;
            SELECT 1 FROM sqlite_schema WHERE name='students' AND type='table' AND trim(sql) LIKE 'CREATE TABLE %';
            """;
        if (command.ExecuteScalar() is null)
            throw new InvalidDataException("The SQLite database must have a students table.");
        command.CommandText = "SELECT prefix, firstName, lastName, classroom, studentCode FROM students LIMIT 20001";
        using var rows = command.ExecuteReader();
        for (int i = 0; rows.Read(); i++)
        {
            if (i == MaxStudents) throw new InvalidDataException("The SQLite roster exceeds 20,000 records.");
            string? Read(int field) => rows.GetValue(field) switch
            {
                DBNull => null,
                string value => value,
                _ => throw new InvalidDataException("SQLite student fields must be text or NULL.")
            };
            yield return new(Read(0), Read(1), Read(2), Read(3), Read(4));
        }
    }
}
