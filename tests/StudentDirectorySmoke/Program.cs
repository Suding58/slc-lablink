using System.Net;
using System.Net.Http.Json;
using System.Text;
using Classroom.Client;
using Classroom.Server;
using Microsoft.Data.Sqlite;

var folder = Path.Combine("test-work", $"directory-{Guid.NewGuid():N}");
var school = new School("http://127.0.0.1:5078/", Path.GetFullPath(Path.Combine(folder, "activity.sqlite")),
    null, null, new Account("teacher", ""), [], []);
var store = new ActivityStore(school);
var clock = new ManualClock();
using var mock = new SchoolEndpoint();
using var directory = new StudentDirectory(["00123"], "fixture-key", mock, store, clock, apiEndpoint: mock.Endpoint);
var first = await directory.Find("00123", default);
if (first is not { StudentCode: "00123", Name: "เด็กหญิง พิมพ์ชนก ตัวอย่าง", Classroom: "ป.4/1" })
    throw new Exception("The school profile was not mapped.");
var second = await directory.Find("00124", default);
if (second is not { StudentCode: "00124", Name: "นักเรียน ตัวอย่าง", Classroom: null })
    throw new Exception("Missing optional values were not handled.");

mock.Status = HttpStatusCode.NotFound;
if (await directory.Find("00123", default) is not null)
    throw new Exception("A remote miss must not use the local roster.");
mock.Status = HttpStatusCode.Unauthorized;
await ExpectUnavailable(directory, "00123");
mock.Status = HttpStatusCode.BadRequest;
clock.Advance(TimeSpan.FromSeconds(16));
await ExpectUnavailable(directory, "00123");
mock.Status = HttpStatusCode.OK;
mock.ReturnWrongId = true;
clock.Advance(TimeSpan.FromSeconds(16));
await ExpectUnavailable(directory, "00123");
mock.ReturnWrongId = false;
mock.Status = HttpStatusCode.TemporaryRedirect;
clock.Advance(TimeSpan.FromSeconds(16));
await ExpectUnavailable(directory, "00123");

using var outage = new SchoolEndpoint { TransportFailure = true };
using var restarted = new StudentDirectory(["00123"], "fixture-key", outage, new ActivityStore(school), clock,
    apiEndpoint: outage.Endpoint);
var cached = await restarted.Find("00124", default);
if (cached is not { StudentCode: "00124", Name: null, Classroom: null })
    throw new Exception("Verified code was not available from SQLite after restart.");
await ExpectUnavailable(restarted, "00123");
await ExpectUnavailable(restarted, "00125");
if (outage.Calls != 1) throw new Exception("Lookups continued immediately during the same outage.");
outage.TransportFailure = false;
clock.Advance(TimeSpan.FromSeconds(16));
if ((await restarted.Find("00124", default))?.Name != "นักเรียน ตัวอย่าง" || outage.Calls != 2)
    throw new Exception("Live lookup did not return after the retry interval.");
outage.TransportFailure = true;
clock.Advance(TimeSpan.FromDays(7));
await ExpectUnavailable(restarted, "00124");

using var unconfigured = new SchoolEndpoint();
using var offline = new StudentDirectory(["00123"], "fixture-key", unconfigured, store, clock);
var local = await offline.Find("00123", default);
if (local is not { StudentCode: "00123", Name: null, Classroom: null } ||
    await offline.Find("123", default) is not null || unconfigured.Calls != 0 ||
    offline.Status() is not { Mode: "legacy", HasKey: false })
    throw new Exception("The offline pilot roster changed.");
Console.WriteLine("PASS school API contract, offline SQLite cache, revoked/unknown/expired codes and upstream recovery");

var mockFile = Path.Combine(folder, "mock.json");
File.WriteAllText(mockFile, """
    {"prefix":"เด็กหญิง","firstName":"ชื่อทดสอบ","lastName":"ตัวอย่าง","classroom":"ป.6/1","studentCode":"00123"}
    """);
using var fixture = new StudentDirectory(["00124"], Path.Combine(folder, "missing.env"), store, mockFile);
if (await fixture.Find("00123", default) is not { Name: "เด็กหญิง ชื่อทดสอบ ตัวอย่าง", Classroom: "ป.6/1" } ||
    await fixture.Find("00124", default) is not null)
    throw new Exception("Local mock must take precedence and resolve only the provided test profile.");
Console.WriteLine("PASS mock JSON preserves leading zeroes and works independently of external credentials");

var environmentFile = Path.Combine(folder, ".env.lookup");
File.WriteAllText(environmentFile, $"""
    STUDENT_LOOKUP_API_URL="{mock.Endpoint}"
    STUDENT_LOOKUP_API_KEY=fixture-key
    """);
using var environmentDirectory = new StudentDirectory([], environmentFile, store);
if (environmentDirectory.Status() is not { Mode: "api", HasKey: true } environmentStatus ||
    environmentStatus.Endpoint != mock.Endpoint)
    throw new Exception("The configured endpoint and key were not read from the environment file.");

var sources = new StudentSourceStore(folder);
mock.Status = HttpStatusCode.OK;
_ = await directory.Find("00124", default);
using var district = new SchoolEndpoint
{
    Endpoint = "https://district.example/registry", Key = "district-key", TransportFailure = true
};
using var configurable = new StudentDirectory(["00123"], "fixture-key", district, store, clock, sources);
configurable.UseApi(new("https://district.example/registry", "district-key"));
await ExpectUnavailable(configurable, "00124");
clock.Advance(TimeSpan.FromSeconds(16));
district.TransportFailure = false;
if ((await configurable.Find("00124", default))?.StudentCode != "00124" || !configurable.Status().HasKey)
    throw new Exception("Custom provider did not receive the configured endpoint and key.");
try
{
    configurable.UseApi(new("https://other.example/registry", null));
    throw new Exception("An existing key was reused at another endpoint.");
}
catch (InvalidDataException) { }
configurable.UseApi(new("https://district.example/registry", null));

await sources.Import("csv", new MemoryStream(Encoding.UTF8.GetBytes(
    "firstName,lastName,studentCode,prefix,classroom\nชื่อ,ทดสอบ,00008,,ป.4/1\n")), default);
if (await configurable.Find("00008", default) is not { Name: "ชื่อ ทดสอบ", Classroom: "ป.4/1" } ||
    await configurable.Find("8", default) is not null || await configurable.Find("00124", default) is not null)
    throw new Exception("The imported CSV roster did not replace the active source and preserve zeroes.");
try
{
    await sources.Import("json", new MemoryStream(Encoding.UTF8.GetBytes(
        """[{"studentCode":8,"firstName":"Name","lastName":"Example"}]""")), default);
    throw new Exception("A numeric student code was accepted.");
}
catch (System.Text.Json.JsonException) { }
if (configurable.Status().Mode != "csv") throw new Exception("Invalid import changed the active source.");
await sources.Import("json", new MemoryStream(Encoding.UTF8.GetBytes(
    """[{"studentCode":"00009","firstName":"Name","lastName":"Example","classroom":null}]""")), default);
if (await configurable.Find("00009", default) is not { Name: "Name Example", Classroom: null })
    throw new Exception("JSON roster was not activated.");

var database = Path.Combine(folder, "students.db");
using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
{
    sqlite.Open();
    using var write = sqlite.CreateCommand();
    write.CommandText = """
        CREATE TABLE students (studentCode TEXT PRIMARY KEY, prefix TEXT, firstName TEXT NOT NULL, lastName TEXT NOT NULL, classroom TEXT);
        INSERT INTO students VALUES ('00010', NULL, 'Database', 'Example', 'P4');
        """;
    write.ExecuteNonQuery();
}
using (var input = File.OpenRead(database)) await sources.Import("sqlite", input, default);
using var reload = new StudentDirectory([], null, new SchoolEndpoint(), store, clock, new StudentSourceStore(folder));
if (await reload.Find("00010", default) is not { Name: "Database Example", Classroom: "P4" } ||
    reload.Status() is not { Mode: "sqlite", Count: 1, HasKey: true })
    throw new Exception("SQLite roster did not persist across restart.");
Console.WriteLine("PASS configurable API and credential isolation, CSV/JSON/SQLite imports, invalid import safety and persistence");

static async Task ExpectUnavailable(StudentDirectory directory, string code)
{
    try { _ = await directory.Find(code, default); }
    catch (StudentDirectoryUnavailableException) { return; }
    throw new Exception("An upstream error was not identified.");
}

sealed class ManualClock : TimeProvider
{
    private DateTimeOffset now = new(2026, 11, 25, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan duration) => now += duration;
}

sealed class SchoolEndpoint : HttpMessageHandler
{
    public string Endpoint { get; init; } = "https://school.example/api/external/students";
    public string Key { get; init; } = "fixture-key";
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    public bool ReturnWrongId { get; set; }
    public bool TransportFailure { get; set; }
    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
    {
        Calls++;
        var requested = request.RequestUri?.Query switch
        {
            "?studentCode=00123" => "00123",
            "?studentCode=00124" => "00124",
            _ => throw new Exception("The student code lost its original formatting.")
        };
        if (request.Method != HttpMethod.Get ||
            request.RequestUri!.GetLeftPart(UriPartial.Path) != Endpoint ||
            request.Headers.Authorization is not { Scheme: "Bearer" } authorization || authorization.Parameter != Key)
            throw new Exception("The lookup request does not match the school contract.");
        if (TransportFailure) throw new HttpRequestException("Synthetic connection failure.");
        return Task.FromResult(new HttpResponseMessage(Status)
        {
            Content = Status == HttpStatusCode.OK ? JsonContent.Create(new
            {
                prefix = requested == "00123" ? "เด็กหญิง" : null,
                firstName = requested == "00123" ? "พิมพ์ชนก" : "นักเรียน",
                lastName = "ตัวอย่าง",
                classroom = requested == "00123" ? "ป.4/1" : null,
                studentCode = ReturnWrongId ? "99999" : requested
            }) : null
        });
    }
}
