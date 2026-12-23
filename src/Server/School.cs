using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Classroom.Client;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Classroom.Server;

sealed record Account(string User, string Hash, string? RecoveryHash = null);
sealed record Device(string Id, string Name, string KeyHash, string? WakeMac = null, string? VmwareVmx = null);
sealed record School(string Origin, string Data, string? Certificate, string? CertificatePasswordVariable,
    Account Teacher, string[]? StudentIds, Device[] Devices, string? StudentLookupEnvironmentFile = null,
    string? StudentLookupMockFile = null)
{
    public const string BroadcastPath = "teacher";
    public static string DevicePath(string id) => $"desk-{id}";
    public static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    public static byte[] HashKey(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
    public static string ConfigPath => Environment.GetEnvironmentVariable("CLASSROOM_CONFIG") ??
        Path.Combine(AppContext.BaseDirectory, "lab", "server.json");

    public static School Load(string? configuration = null)
    {
        var path = Path.GetFullPath(configuration ?? ConfigPath);
        var school = JsonSerializer.Deserialize<School>(File.ReadAllText(path), Config.Json)
            ?? throw new InvalidDataException("server.json is empty.");
        var ids = school.StudentIds ?? [];
        if (ids.Any(id => !StudentLogin.IsValidId(id)) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new InvalidDataException("studentIds in server.json must be unique strings of 1–20 digits.");
        using var api = new ClassroomApi(school.Origin);
        var root = Path.GetDirectoryName(path)!;
        return school with
        {
            Data = Path.GetFullPath(school.Data, root),
            Certificate = school.Certificate is null ? null : Path.GetFullPath(school.Certificate, root),
            StudentIds = ids,
            StudentLookupEnvironmentFile = school.StudentLookupEnvironmentFile is { } file
                ? Path.GetFullPath(file, root) : null,
            StudentLookupMockFile = school.StudentLookupMockFile is { } mock
                ? Path.GetFullPath(mock, root) : null
        };
    }

    public static void Initialize(string root, string origin, int count, TeacherAccountSetup? setup = null)
    {
        using var api = new ClassroomApi(origin);
        if (count is < 1 or > StationEnrollment.RoomCapacity) throw new ArgumentOutOfRangeException(nameof(count));
        Directory.CreateDirectory(root);
        string serverPath = Path.Combine(root, "server.json");
        if (File.Exists(serverPath)) throw new IOException("This lab already has a server.json.");
        if (setup is not null) ValidateSetup(setup);
        var teacher = setup?.Account ?? new Login("teacher", Secret());
        var studentIds = Enumerable.Range(10001, count).Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray();
        var devices = Enumerable.Range(1, count).Select(i => (Id: $"pc{i:00}", Key: Secret())).ToArray();
        var school = new School(api.Origin.AbsoluteUri, "activity.sqlite", api.Origin.Scheme == "https" ? "server.pfx" : null,
            "CLASSROOM_CERT_PASSWORD", Access.CreateAccount(teacher, setup?.RecoveryCode),
            studentIds,
            devices.Select(x => new Device(x.Id, x.Id.ToUpperInvariant(), Convert.ToHexString(HashKey(x.Key)))).ToArray());
        void Write(string name, object content)
        {
            using var file = new FileStream(Path.Combine(root, name), FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(file, content, Config.Json);
        }
        Write("server.json", school);
        Write("teacher.json", new AgentConfig(school.Origin));
        foreach (var device in devices)
            Write($"{device.Id}.json", new AgentConfig(school.Origin, device.Id, device.Key));
        if (setup is null) Write("credentials.json", new { teacher, studentIds });
        Console.WriteLine($"Created lab configuration in {Path.GetFullPath(root)}");
    }

    public static void ExpandRoom(string configuration)
    {
        var school = Load(configuration);
        var existing = school.Devices.Select(device => device.Id).ToHashSet(StringComparer.Ordinal);
        if (existing.Count != school.Devices.Length || existing.Any(id => StationEnrollment.DeviceId(id) != id))
            throw new InvalidDataException("ตรวจพบรหัสเครื่องซ้ำหรืออยู่นอกช่วง PC01–PC100");
        if (existing.Count == StationEnrollment.RoomCapacity) return;

        // Keep custom fields, accounts and existing keys intact. New slots use
        // normal administrator-approved enrollment; no reusable keys are exported.
        var root = JsonNode.Parse(File.ReadAllText(configuration),
            new JsonNodeOptions { PropertyNameCaseInsensitive = true })!.AsObject();
        var devices = root["devices"]!.AsArray();
        for (int n = 1; n <= StationEnrollment.RoomCapacity; n++)
        {
            var id = $"pc{n:00}";
            if (existing.Contains(id)) continue;
            var slot = new Device(id, id.ToUpperInvariant(), Convert.ToHexString(HashKey(Secret())));
            devices.Add(JsonSerializer.SerializeToNode(slot, Config.Json));
        }
        var temp = configuration + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, root.ToJsonString(Config.Json));
            _ = Load(temp);
            File.Replace(temp, configuration, null);
        }
        finally { File.Delete(temp); }
    }

    public static void SetInstalledTeacherAccount(string configuration, TeacherAccountSetup setup)
    {
        ValidateSetup(setup);
        _ = Load(configuration);
        Access.WriteAccount(configuration, Access.CreateAccount(setup.Account, setup.RecoveryCode));
    }

    private static void ValidateSetup(TeacherAccountSetup setup)
    {
        if (!TeacherCredentials.ValidNew(setup.Account) || !TeacherCredentials.ValidRecoveryCode(setup.RecoveryCode))
            throw new InvalidDataException("Invalid teacher account setup.");
    }
}

sealed class Access(School school, StationPairings pairings)
{
    private static readonly PasswordHasher<string> Passwords = new();
    private static string AccountPath => AccountFile(School.ConfigPath);
    private readonly object accountGate = new();
    private Account teacher = File.Exists(AccountPath)
        ? JsonSerializer.Deserialize<Account>(File.ReadAllText(AccountPath), Config.Json)
            ?? throw new InvalidDataException("teacher-account.json is empty.")
        : school.Teacher;
    private readonly ConcurrentDictionary<string, DateTimeOffset> teachers = new();

    public static Account CreateAccount(Login login, string? recovery) => new(login.User,
        Passwords.HashPassword(login.User, login.Password), recovery is null ? null :
        Convert.ToHexString(School.HashKey(TeacherCredentials.NormalizeRecoveryCode(recovery))));

    private static string AccountFile(string configuration) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configuration))!, "teacher-account.json");

    public static void WriteAccount(string configuration, Account account)
    {
        var path = AccountFile(configuration);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(account, Config.Json));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private bool Matches(Login login) => string.Equals(teacher.User, login.User, StringComparison.OrdinalIgnoreCase)
        && Passwords.VerifyHashedPassword(teacher.User, teacher.Hash, login.Password) != PasswordVerificationResult.Failed;

    public bool Verify(Login login)
    {
        lock (accountGate) return Matches(login);
    }

    public TeacherToken? SignIn(Login login)
    {
        lock (accountGate) return Matches(login) ? new TeacherToken(IssueTeacher()) : null;
    }

    public TeacherRecoveryCode? ChangeAccount(TeacherAccountChange change, string? token, bool recovery)
    {
        lock (accountGate)
        {
            if (recovery)
            {
                if (teacher.RecoveryHash is not { } hash || !CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(hash), School.HashKey(TeacherCredentials.NormalizeRecoveryCode(change.Proof)))) return null;
            }
            else if (token is null || !teachers.TryGetValue(token, out var until) || until <= DateTimeOffset.UtcNow ||
                !Matches(new Login(teacher.User, change.Proof))) return null;

            var code = TeacherCredentials.NewRecoveryCode();
            var next = CreateAccount(change.NewAccount, code);
            WriteAccount(School.ConfigPath, next);
            teacher = next;
            teachers.Clear();
            return new TeacherRecoveryCode(code);
        }
    }

    private string IssueTeacher()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var credential in teachers)
            if (credential.Value <= now) teachers.TryRemove(credential.Key, out _);
        var token = $"t.{School.Secret()}";
        teachers[token] = now.AddHours(8);
        return token;
    }

    public ClaimsPrincipal? Authenticate(string token)
    {
        if (token.StartsWith("t.", StringComparison.Ordinal))
            return teachers.TryGetValue(token, out var until) && until > DateTimeOffset.UtcNow
                ? Principal(teacher.User, "teacher", Convert.ToHexString(School.HashKey(token))) : null;
        var separator = token.IndexOf('.');
        if (separator <= 0 || token.Length - separator != 49) return null;
        var device = token[..separator];
        return pairings.Authenticate(device, token[(separator + 1)..], out var credential)
            ? Principal(device, "device", credential!) : null;
    }

    private static ClaimsPrincipal Principal(string id, string role, string session) => new(new ClaimsIdentity(
        new[] { new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Role, role),
            new Claim("credential", session) }, "classroom"));
}

sealed class Bearer(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, Access access) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(AuthenticateResult.NoResult());
        var principal = access.Authenticate(header[7..]);
        return Task.FromResult(principal is null ? AuthenticateResult.Fail("Invalid credential.") :
            AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }
}
