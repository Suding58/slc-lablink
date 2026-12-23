using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Classroom.Client;

public sealed record Login(string User, string Password);
public sealed record TeacherAccountSetup(Login Account, string RecoveryCode);
public sealed record TeacherAccountChange(Login NewAccount, string Proof);
public sealed record TeacherRecoveryCode(string RecoveryCode);
public static class TeacherCredentials
{
    public static bool ValidNew(Login? login) =>
        login?.User is { Length: >= 1 and <= 64 } user && user == user.Trim() && !user.Any(char.IsControl) &&
        login.Password is { Length: >= 8 and <= 256 } password && !string.IsNullOrWhiteSpace(password);

    public static string NewRecoveryCode() => string.Join("-", Enumerable.Range(0, 6)
        .Select(_ => Convert.ToHexString(RandomNumberGenerator.GetBytes(2))));

    public static string NormalizeRecoveryCode(string code) => code.Replace("-", "").Trim().ToUpperInvariant();

    public static bool ValidRecoveryCode(string? code) => code is { Length: <= 64 } &&
        NormalizeRecoveryCode(code) is { Length: 24 } value && value.All(Uri.IsHexDigit);
}
public sealed record StudentLogin(string StudentId)
{
    public const int OfflineGraceSeconds = 12;
    public static bool IsValidId(string? id) => id is { Length: >= 1 and <= 20 } && id.All(char.IsAsciiDigit);
}
public sealed record TeacherToken(string Token);
public sealed record StudentSession(string Id, string User);
public sealed record StudentLoginConflict(string StationName);
public sealed record StudentLogout(string SessionId);
public sealed record StudentPulse(string? SessionId, bool Video, string? VideoError, bool ExtendedViewer = false,
    bool PresentationModes = false, bool LockControls = false, StationLocks AppliedLocks = StationLocks.None,
    bool Management = false, bool WebManagement = false, string? WebRevision = null, bool WebRuleFailed = false,
    bool ClassroomWeb = false, EntryState Entry = EntryState.Unknown, bool NativeWebPolicy = false,
    bool WallpaperTools = false, bool SignOutTools = false, bool ScreenNotices = false, string? StationName = null,
    bool AppPolicyReporting = false, string? AppPolicyRevision = null, bool CursorSeparated = false, int? OutputVolume = null, bool Workflow = false,
    bool CloseOpenAppsTools = false, StationVersion? Version = null, string? DetectedWakeMac = null,
    bool DesktopUnavailable = false, bool DesktopActions = false, PowerBlockReason PowerBlock = PowerBlockReason.None,
    Guid? WindowsSessionInstance = null, bool ClipboardTools = false, bool LargeFileTransfers = false,
    bool ExtendedFileTransfers = false, WebPolicyIssue? WebIssue = null);
public sealed record StationVersion(string Display, string Build, bool RemoteUpdate = false, bool UpdateService = false)
{
    public bool IsValid() => LanRelease.IsThreePartVersion(Display) && LanRelease.IsThreePartVersion(Build);
}
public enum EntryState { Unknown, Waiting, Student, Guest }
public sealed record StationState(string Capture, bool Control, bool Broadcast, bool BroadcastFullScreen = false,
    StationLocks Locks = StationLocks.None, ScreenNotice? Notice = null, string? RoomName = null, bool FallbackCapture = false,
    string? AdministratorStationName = null, bool SeparateCursor = false, PowerOrder? Power = null,
    int? LockSeconds = null, StationLocks RestoreLocks = StationLocks.None, Guid? BroadcastSnapshot = null,
    bool SessionRejected = false);

[Flags]
public enum StationLocks
{
    None = 0,
    Screen = 1,
    Mouse = 2,
    Keyboard = 4,
    All = Screen | Mouse | Keyboard
}

public sealed record DeskLock(string Device, StationLocks Locks, DateTimeOffset? Expires = null,
    StationLocks Restore = StationLocks.None);
public sealed record Desk(string Id, string Name, bool Online, string? Student, bool Video, string? VideoError,
    string? StudentName = null, string? StudentClassroom = null, bool ExtendedViewer = false, bool PresentationModes = false,
    bool LockControls = false, StationLocks AppliedLocks = StationLocks.None,
    bool Management = false, bool WebManagement = false, bool WakeSupported = false,
    string? WebRevision = null, bool WebRuleFailed = false, bool ClassroomWeb = false, EntryState Entry = EntryState.Unknown,
    bool NativeWebPolicy = false, bool WallpaperTools = false, bool SignOutTools = false, bool ScreenNotices = false,
    string? Address = null, string? StationName = null, Guid? PairingId = null, bool HasAdministratorName = false,
    bool AppPolicyReporting = false, string? AppPolicyRevision = null, DateTimeOffset? LastSeen = null, bool CursorSeparated = false,
    int? OutputVolume = null, bool Workflow = false, string? ServiceIssue = null,
    DateTimeOffset? LockExpires = null, DateTimeOffset? WebExpires = null, bool CloseOpenAppsTools = false,
    StationVersion? Version = null, string? WakeMac = null, string? DetectedWakeMac = null,
    bool DesktopUnavailable = false, bool DesktopActions = false, PowerBlockReason PowerBlock = PowerBlockReason.None,
    bool WindowsSessionTools = false, bool ClipboardTools = false, bool LargeFileTransfers = false,
    bool ExtendedFileTransfers = false, WebPolicyIssue? WebIssue = null)
{
    public bool CanReceiveFile(long bytes) => ExtendedFileTransfers ||
        bytes <= (LargeFileTransfers ? ManagementLimits.PreviousTransferLimit : ManagementLimits.MaxFileBytes);

    public string StudentLabel()
    {
        if (Student is null) return "ยังไม่ระบุผู้ใช้";
        return string.Join(" · ", new[] { Student, StudentName, StudentClassroom }.Where(value => !string.IsNullOrEmpty(value)));
    }
}
public sealed record ViewPlan(string[] Desks, string? Focus, bool Control, bool Broadcast, bool NativeResolution = false,
    bool BroadcastFullScreen = false, DeskLock[]? Locks = null, bool SeparateCursor = false,
    string[]? BroadcastTargets = null, Guid? BroadcastSnapshot = null, BroadcastStill[]? BroadcastStills = null);
public sealed record BroadcastStill(string Device, Guid Snapshot);
public sealed record ScreenCursor(double X, double Y, bool Visible, string Shape = "arrow")
{
    public bool Valid() => X is >= 0 and <= 1 && Y is >= 0 and <= 1 &&
        Shape is "arrow" or "text" or "link" or "crosshair" or "wait" or "resize-ew" or "resize-ns" or "move";
}
public sealed record MediaRequest(string Path, string Action);
public sealed record MediaTicket(string Path, string Token);
public sealed record Activity(string Id, string Type, string? Value, string? SessionId,
    DateTimeOffset Occurred, bool TeacherControl = false);
public sealed record ActivityReceipt(string[] Saved, string[] Rejected);
public sealed record HistoryItem(string Id, string Device, string Type, string? Value, string? Student,
    DateTimeOffset Occurred, bool TeacherControl);
public sealed record InputAction(string Kind, double X = 0, double Y = 0, int Key = 0,
    double EndX = 0, double EndY = 0, int Wheel = 0, string? ClipboardText = null)
{
    public const int MaxClipboardLength = 8_192;

    public bool Valid() => (Kind == "paste" || ClipboardText is null) && (Kind switch
    {
          "click" or "right" or "move" => Point(X, Y),
        "drag" => Point(X, Y) && Point(EndX, EndY),
        "wheel" => Point(X, Y) && Wheel is >= -8 and <= 8 and not 0,
        "key" => Key is >= 8 and <= 90 && Key is not (16 or 17 or 18 or 20 or 27),
        "paste" => ClipboardText is { Length: > 0 and <= MaxClipboardLength } && !ClipboardText.Contains('\0'),
        _ => false
    });

    private static bool Point(double x, double y) => x is >= 0 and <= 1 && y is >= 0 and <= 1;
}
public sealed record Notice(string Message);
public sealed record ChatItem(string Device, string? Student, string Message, DateTimeOffset Occurred,
    bool FromAdministrator = false, long Id = 0);
public sealed record ConversationDigest(ChatItem Latest, int Unread);
public sealed record LocalHostConfig(string ServerExecutable, string ServerConfig, string CertificatePasswordFile,
    string MediaExecutable, string MediaConfig)
{
    internal LocalHostConfig Resolve(string folder) => new(
        Path.GetFullPath(ServerExecutable, folder), Path.GetFullPath(ServerConfig, folder),
        Path.GetFullPath(CertificatePasswordFile, folder), Path.GetFullPath(MediaExecutable, folder),
        Path.GetFullPath(MediaConfig, folder));
}
public sealed record AgentConfig(string Origin, string? DeviceId = null, string? DeviceKey = null,
    string? Ffmpeg = null, string? Data = null, string? CertificateSha256 = null, bool GdiCapture = false,
    LocalHostConfig? LocalHost = null, DeferredStationPairing? PendingPairing = null,
    string? StationName = null, string? RoomName = null, string? PolicyUserSid = null);

public static class Config
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static AgentConfig Read(string[] args, string defaultName)
    {
        var path = args.Length == 0 ? Path.Combine(AppContext.BaseDirectory, defaultName) : args[0];
        var config = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("Configuration is empty.");
        if (config.PendingPairing is { } pending)
        {
            if (defaultName != "student.json" || config.Origin != "" || config.DeviceId is not null || config.DeviceKey is not null ||
                config.CertificateSha256 is not null || config.LocalHost is not null ||
                LanDiscovery.PairingRoomName(pending.RoomName) != pending.RoomName || pending.RoomName is null ||
                !RoomSetupFile.ValidSecret(pending.Secret))
                throw new InvalidDataException("ข้อมูลรอจับคู่เครื่องผู้ใช้ไม่ถูกต้อง");
        }
        else
        {
            using var validation = new ClassroomApi(config.Origin, config.CertificateSha256);
        }
        var root = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return config with
        {
            Ffmpeg = config.Ffmpeg is null ? null : Path.GetFullPath(config.Ffmpeg, root),
            Data = config.Data is null ? null : Path.GetFullPath(config.Data, root),
            LocalHost = config.LocalHost?.Resolve(root)
        };
    }

    public static AgentConfig ReadStationProfile(string path) => ValidateStationProfile(Read([Path.GetFullPath(path)], "student.json"));

    public static AgentConfig ValidateStationProfile(AgentConfig config)
    {
        if (config.DeviceId is not { } id || StationEnrollment.DeviceId(id) != id ||
            config.DeviceKey is not { Length: 48 } key || !key.All(Uri.IsHexDigit) ||
            config.CertificateSha256 is not { } pin || !TlsPin.Valid(pin))
            throw new InvalidDataException("เลือกไฟล์ตั้งค่าเครื่อง PC01–PC100 ที่สร้างจากเครื่องผู้ดูแลและมีข้อมูลยืนยันตัวตน");
        return config;
    }
}

public sealed class ClassroomApi : IDisposable
{
    private readonly TimeSpan requestTimeout;
    private readonly HttpClient http;

    public ClassroomApi(string origin, string? certificateSha256 = null, TimeSpan? timeout = null)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) ||
            uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("Use an HTTPS server origin, or HTTP on loopback for the local test.");
        if (certificateSha256 is not null && (uri.Scheme != "https" || !TlsPin.Valid(certificateSha256)))
            throw new ArgumentException("The pilot certificate pin must be a SHA-256 fingerprint for an HTTPS origin.");
        var transport = TlsPin.Transport(uri, certificateSha256);
        requestTimeout = timeout ?? TimeSpan.FromSeconds(4);
        http = new HttpClient(transport) { BaseAddress = uri, Timeout = Timeout.InfiniteTimeSpan };
    }

    public Uri Origin => http.BaseAddress!;
    public string? Token { get; set; }

    public async Task<T> Get<T>(string path, CancellationToken stop = default)
    {
        using var response = await Send(HttpMethod.Get, path, null, stop);
        return (await response.Content.ReadFromJsonAsync<T>(cancellationToken: stop)) ??
            throw new InvalidDataException("Empty server response.");
    }

    public async Task<(StudentSession? Session, string? ActiveStation)> SignInStudent(StudentLogin login, CancellationToken stop)
    {
        using var response = await SendContent(HttpMethod.Post, "api/station/login", JsonContent.Create(login), stop,
            allowConflict: true);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            // Earlier servers return an empty 409 without a station label.
            if (response.Content.Headers.ContentLength == 0) return (null, null);
            try
            {
                var conflict = await response.Content.ReadFromJsonAsync<StudentLoginConflict>(cancellationToken: stop);
                return (null, StationEnrollment.StationName(conflict?.StationName));
            }
            catch (JsonException) { return (null, null); }
        }
        var session = await response.Content.ReadFromJsonAsync<StudentSession>(cancellationToken: stop);
        return (session ?? throw new InvalidDataException("Empty login response."), null);
    }

    public async Task<T> Post<T>(string path, object body, CancellationToken stop = default)
    {
        using var response = await Send(HttpMethod.Post, path, body, stop);
        return (await response.Content.ReadFromJsonAsync<T>(cancellationToken: stop)) ??
            throw new InvalidDataException("Empty server response.");
    }

    public async Task Post(string path, object body, CancellationToken stop = default)
    {
        using var response = await Send(HttpMethod.Post, path, body, stop);
    }

    public async Task<T> Upload<T>(string path, Stream stream, CancellationToken stop = default, TimeSpan? timeout = null)
    {
        using var response = await SendContent(HttpMethod.Post, path, new StreamContent(stream), stop, timeout: timeout);
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: stop)
            ?? throw new InvalidDataException("Empty server response.");
    }

    public async Task Download(string path, Stream destination, CancellationToken stop = default)
    {
        using var response = await SendContent(HttpMethod.Get, path, null, stop, stream: true);
        await response.Content.CopyToAsync(destination, stop);
    }

    public async Task PostImage(string path, byte[] bytes, CancellationToken stop)
    {
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        using var response = await SendContent(HttpMethod.Post, path, content, stop);
    }

    // Use the short-lived read ticket, never the station credential, even during player recovery.
    public async Task<byte[]?> ReadBroadcastFrame(MediaTicket ticket, CancellationToken stop)
    {
        if (ticket.Path != "teacher") throw new ArgumentException("Expected a broadcast ticket.", nameof(ticket));
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/media/fallback/teacher");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ticket.Token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent) return null;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "image/jpeg") return null;
        await response.Content.LoadIntoBufferAsync(256 * 1024, deadline.Token);
        return await response.Content.ReadAsByteArrayAsync(deadline.Token);
    }

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body, CancellationToken stop) =>
        SendContent(method, path, body is null ? null : JsonContent.Create(body), stop);

    private async Task<HttpResponseMessage> SendContent(HttpMethod method, string path, HttpContent? content,
        CancellationToken stop, bool stream = false, TimeSpan? timeout = null, bool allowConflict = false)
    {
        using var request = new HttpRequestMessage(method, path);
        if (Token is { } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = content;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(timeout ?? requestTimeout);
        var response = await http.SendAsync(request,
            stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, deadline.Token);
        if (response.IsSuccessStatusCode || (allowConflict && response.StatusCode == System.Net.HttpStatusCode.Conflict))
            return response;
        var statusCode = response.StatusCode;
        response.Dispose();
        throw new HttpRequestException($"Server returned {(int)statusCode}.", null, statusCode);
    }

    public void Dispose() => http.Dispose();

}

public static class TlsPin
{
    internal static HttpClientHandler Transport(Uri origin, string? pin)
    {
        var transport = new HttpClientHandler { AllowAutoRedirect = false };
        if (pin is not null)
            transport.ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
                request.RequestUri is { } address && address.GetLeftPart(UriPartial.Authority) ==
                    origin.GetLeftPart(UriPartial.Authority) && MatchesOrigin(pin, certificate, errors, origin);
        return transport;
    }

    public static bool Valid(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    // An exact, previously pinned certificate identifies this room even after its LAN IPv4 changes.
    // Only the hostname error is waived, and only for numeric LAN destinations.
    public static bool MatchesOrigin(string pin, X509Certificate? certificate, SslPolicyErrors errors, Uri origin)
    {
        if (origin.Scheme == "https" && System.Net.IPAddress.TryParse(origin.IdnHost, out var address) &&
            LanDiscovery.IsLanAddress(address))
            errors &= ~SslPolicyErrors.RemoteCertificateNameMismatch;
        return Matches(pin, certificate, errors);
    }

    public static bool Matches(string pin, X509Certificate? certificate, SslPolicyErrors errors)
    {
        return certificate is not null && Valid(pin) &&
            (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
            CheckTime(certificate) && string.Equals(pin, certificate.GetCertHashString(HashAlgorithmName.SHA256),
                StringComparison.OrdinalIgnoreCase);
    }

    private static bool CheckTime(X509Certificate certificate)
    {
        if (certificate is not X509Certificate2 detailed) return false;
        var now = DateTime.UtcNow;
        return now >= detailed.NotBefore.ToUniversalTime() && now <= detailed.NotAfter.ToUniversalTime();
    }
}
