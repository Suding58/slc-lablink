using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Classroom.Client;

public sealed record EnrollmentStart(string DeviceId, string Secret);
public sealed record DeferredStationPairing(string RoomName, string Secret)
{
    public static DeferredStationPairing Create(string roomName) => new(roomName, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
}
public sealed record RoomEnrollmentStart(string RoomName, string ComputerName, string Secret, string? StationName = null);
public sealed record EnrollmentRequest(Guid Id, string DeviceId, string Address, DateTimeOffset Expires,
    string? RoomName = null, string? ComputerName = null, string? Comparison = null, bool ApprovalWithoutCode = false,
    string? StationName = null);
public sealed record EnrollmentStatus(string State, string? DeviceId = null);
public sealed record EnrollmentDecision(bool Approve, string? Code = null);
public sealed record StationPairing(string DeviceId, Guid PairingId, string? Address, DateTimeOffset? PairedAt,
    string? AdministratorName = null, string? WakeMac = null);
public sealed record ReleaseStationPairing(Guid PairingId);
public sealed record RenamePairedStation(Guid PairingId, string? Name);
public sealed record SetStationWakeMac(Guid PairingId, string? Mac);
public sealed record ImportStationProfile(string DeviceId, string Key);
public sealed record RoomSetupStatus(DateTimeOffset? Expires);
public sealed record RoomSetupRequest(string Token, string InstallationSecret);
public sealed record RoomSetupFile(int Version, string Origin, string CertificateSha256, string Token, DateTimeOffset Expires)
{
    public const string FileName = "SLC LabLink Room.json";
    public const int CurrentVersion = 1;
    public const int MaxFileSize = 4096;
    public static bool ValidSecret(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}

public static class StationEnrollment
{
    public const int RoomCapacity = 100;
    public const int MaxStationNameLength = 48;

    public static string? StationName(string? text)
    {
        var name = text?.Trim();
        return name is { Length: > 0 and <= MaxStationNameLength } &&
            !name.Any(ch => char.IsControl(ch) || char.GetUnicodeCategory(ch) == UnicodeCategory.Format) ? name : null;
    }

    public static async Task<AgentConfig> ActivateImportedProfile(AgentConfig profile, CancellationToken stop = default)
    {
        using var api = new ClassroomApi(profile.Origin, profile.CertificateSha256);
        AgentConfig activated;
        try
        {
            activated = await api.Post<AgentConfig>("api/enrollment/import",
                new ImportStationProfile(profile.DeviceId!, profile.DeviceKey!), stop);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { return profile; }
        if (activated.DeviceId != profile.DeviceId || activated.DeviceKey is not { Length: 48 } key || !key.All(Uri.IsHexDigit) ||
            !string.Equals(activated.CertificateSha256, profile.CertificateSha256, StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(activated.Origin, UriKind.Absolute, out var address) || address != api.Origin)
            throw new InvalidDataException("เครื่องผู้ดูแลส่งโปรไฟล์เครื่องกลับมาไม่ตรงกับไฟล์นำเข้า");
        return profile with { DeviceKey = key };
    }

    public static string? DeviceId(string value)
    {
        var id = value.Trim().ToLowerInvariant();
        return id is { Length: 4 or 5 } && id.StartsWith("pc", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var n) &&
            n is >= 1 and <= RoomCapacity && id == $"pc{n:00}" ? id : null;
    }

    public static string Code(Guid id, string secret, string fingerprint)
    {
        var data = Encoding.ASCII.GetBytes($"SLC LabLink enrollment {id:N} {secret} {fingerprint.ToUpperInvariant()}");
        var number = BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(data)) % 1_000_000;
        return number.ToString("D6", CultureInfo.InvariantCulture);
    }

    public static async Task<string> DiscoverCertificate(Uri origin, CancellationToken cancellation)
    {
        if (origin.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("Pairing requires HTTPS.", nameof(origin));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        await client.ConnectAsync(origin.IdnHost, origin.Port, deadline.Token);
        string? fingerprint = null;
        using var tls = new SslStream(client.GetStream(), false, (_, certificate, _, errors) =>
        {
            // This connection only reads the peer certificate. The operator verifies it
            // by comparing a code over a separate channel before a profile can be saved.
            if (certificate is null) return false;
            fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            return TlsPin.MatchesOrigin(fingerprint, certificate, errors, origin);
        });
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = origin.IdnHost }, deadline.Token);
        return fingerprint ?? throw new InvalidDataException("Missing server certificate.");
    }
}
