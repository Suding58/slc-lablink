using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Classroom.Client;

namespace Classroom.Server;

sealed class Enrollment(School school, StationPairings pairings, string fingerprint, bool managedLan = false, string? roomName = null)
{
    private sealed class Pending(EnrollmentRequest request, string secret)
    {
        public EnrollmentRequest Request { get; set; } = request;
        public string Secret { get; } = secret;
        public string State { get; set; } = "pending";
        public AgentConfig? Profile { get; set; }
    }

    private readonly object gate = new();
    private readonly Dictionary<Guid, Pending> pending = [];
    private readonly Dictionary<string, AgentConfig> roomInstallations = new(StringComparer.OrdinalIgnoreCase);
    private byte[]? roomSetupTokenHash;
    private DateTimeOffset roomSetupExpires;

    public RoomSetupStatus GetRoomSetupStatus()
    {
        lock (gate)
        {
            PurgeRoomSetup();
            return new(roomSetupTokenHash is null ? null : roomSetupExpires);
        }
    }

    public IResult CreateRoomSetup()
    {
        var configured = new Uri(school.Origin);
        var origin = managedLan ? LanDiscovery.PreferredOrigin(configured) : configured;
        if (origin is null || origin.IsLoopback) return Results.Conflict();
        lock (gate)
        {
            var token = RandomNumberGenerator.GetBytes(32);
            roomSetupTokenHash = SHA256.HashData(token);
            roomSetupExpires = DateTimeOffset.UtcNow.AddMinutes(30);
            roomInstallations.Clear();
            return Results.Ok(new RoomSetupFile(RoomSetupFile.CurrentVersion, origin.AbsoluteUri, fingerprint,
                Convert.ToHexString(token), roomSetupExpires));
        }
    }

    public IResult RevokeRoomSetup()
    {
        lock (gate) ResetRoomSetup();
        return Results.NoContent();
    }

    public IResult AutoPair(RoomSetupRequest input, HttpContext context)
    {
        if (!RoomSetupFile.ValidSecret(input.Token) || !RoomSetupFile.ValidSecret(input.InstallationSecret))
            return Results.BadRequest();
        lock (gate)
        {
            PurgeRoomSetup();
            if (roomSetupTokenHash is null || !CryptographicOperations.FixedTimeEquals(roomSetupTokenHash,
                SHA256.HashData(Convert.FromHexString(input.Token))))
                return Results.Unauthorized();

            if (roomInstallations.TryGetValue(input.InstallationSecret, out var existing))
                return pairings.Authenticate(existing.DeviceId!, existing.DeviceKey!, out _)
                    ? Results.Ok(existing with { Origin = Origin(context) }) : Results.StatusCode(StatusCodes.Status410Gone);

            Purge();
            var free = AvailableDevice();
            if (free is null) return Results.Conflict();
            var key = pairings.Pair(free.Id, Guid.NewGuid(), context.Connection.RemoteIpAddress?.ToString());
            if (key is null) return Results.Conflict();
            var profile = Profile(free.Id, key, context);
            roomInstallations.Add(input.InstallationSecret, profile);
            return Results.Ok(profile);
        }
    }

    private void PurgeRoomSetup()
    {
        if (roomSetupTokenHash is not null && roomSetupExpires <= DateTimeOffset.UtcNow) ResetRoomSetup();
    }

    private void ResetRoomSetup()
    {
        roomSetupTokenHash = null;
        roomInstallations.Clear();
    }

    public IResult Start(EnrollmentStart input, HttpContext context)
    {
        if (input.DeviceId is null || StationEnrollment.DeviceId(input.DeviceId) != input.DeviceId ||
            input.Secret is not { Length: 64 } secret || !secret.All(Uri.IsHexDigit))
            return Results.BadRequest();
        if (!school.Devices.Any(known => known.Id == input.DeviceId)) return Results.NotFound();
        lock (gate)
        {
            Purge();
            var existing = pending.Values.FirstOrDefault(item => item.Request.DeviceId == input.DeviceId && Matches(item.Secret, secret));
            if (existing is not null) return Results.Ok(existing.Request);
            if (Occupied(input.DeviceId)) return Results.Conflict();
            if (pending.Count >= 160 || pending.Values.Count(item => item.Request.DeviceId == input.DeviceId) >= 4)
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            var request = new EnrollmentRequest(Guid.NewGuid(), input.DeviceId,
                context.Connection.RemoteIpAddress?.ToString() ?? "—", DateTimeOffset.UtcNow.AddMinutes(4),
                ApprovalWithoutCode: true);
            pending.Add(request.Id, new Pending(request, secret));
            return Results.Ok(request);
        }
    }

    public EnrollmentRequest[] Requests()
    {
        lock (gate)
        {
            Purge();
            return pending.Values.Where(item => item.State == "pending" &&
                    (item.Request.RoomName is not null || !Occupied(item.Request.DeviceId)))
                .Select(item => item.Request.RoomName is null ? item.Request : item.Request with
                { Comparison = StationEnrollment.Code(item.Request.Id, item.Secret, fingerprint) })
                .OrderBy(item => item.Expires).ToArray();
        }
    }

    public IResult StartDiscovered(RoomEnrollmentStart input, HttpContext context)
    {
        if (!managedLan || roomName is null) return Results.NotFound();
        if (LanDiscovery.PairingRoomName(input.RoomName) is not { } requestedRoom ||
            input.ComputerName?.Trim() is not { Length: > 0 and <= 64 } computer || computer.Any(char.IsControl) ||
            !RoomSetupFile.ValidSecret(input.Secret)) return Results.BadRequest();
        if (!string.Equals(requestedRoom, roomName, StringComparison.OrdinalIgnoreCase)) return Results.NotFound();
        var stationName = StationEnrollment.StationName(input.StationName);
        lock (gate)
        {
            Purge();
            var existing = pending.Values.FirstOrDefault(item => item.Request.RoomName is not null && Matches(item.Secret, input.Secret));
            if (existing is not null)
            {
                if (existing.State == "pending")
                    existing.Request = existing.Request with { StationName = stationName };
                return Results.Ok(existing.Request);
            }
            if (pending.Count >= 160) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            var address = context.Connection.RemoteIpAddress?.ToString() ?? "—";
            if (pending.Values.Count(item => item.Request.RoomName is not null && item.Request.Address == address &&
                item.Profile is null && item.State is "pending" or "approved") >= StationEnrollment.RoomCapacity)
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            var request = new EnrollmentRequest(Guid.NewGuid(), "", address, DateTimeOffset.UtcNow.AddMinutes(4), roomName, computer,
                ApprovalWithoutCode: true, StationName: stationName);
            pending.Add(request.Id, new Pending(request, input.Secret));
            return Results.Ok(request);
        }
    }

    public IResult Decide(Guid id, EnrollmentDecision decision)
    {
        lock (gate)
        {
            Purge();
            if (!pending.TryGetValue(id, out var item) || item.State != "pending") return Results.NotFound();
            if (decision.Approve)
            {
                // Older clients may still send the comparison code. The authenticated administrator can approve directly.
                if (decision.Code is { } code && (code.Length != 6 || !code.All(char.IsAsciiDigit) ||
                    !Matches(code, StationEnrollment.Code(id, item.Secret, fingerprint)))) return Results.BadRequest();
                if (item.Request.RoomName is not null)
                {
                    if (AvailableDevice() is not { } free) return Results.Conflict();
                    item.Request = item.Request with { DeviceId = free.Id };
                }
                else if (Occupied(item.Request.DeviceId)) return Results.Conflict();
            }
            item.State = decision.Approve ? "approved" : "denied";
            return Results.NoContent();
        }
    }

    public IResult Read(Guid id, HttpContext context)
    {
        lock (gate)
        {
            var item = Authorized(id, context);
            if (item is null) return Results.NotFound();
            var state = item.State == "pending" && item.Request.RoomName is null && Occupied(item.Request.DeviceId) ? "occupied" : item.State;
            return Results.Ok(new EnrollmentStatus(state, state == "approved" ? item.Request.DeviceId : null));
        }
    }

    public IResult Claim(Guid id, HttpContext context)
    {
        lock (gate)
        {
            var item = Authorized(id, context);
            if (item is null) return Results.NotFound();
            if (item.Profile is { } existing) return Results.Ok(existing with { Origin = Origin(context) });
            if (item.State != "approved") return Results.Conflict();
            var device = item.Request.DeviceId;
            if (pairings.Pair(device, item.Request.Id, item.Request.Address) is not { } key) return Results.Conflict();
            item.Profile = Profile(device, key, context);
            return Results.Ok(item.Profile);
        }
    }

    public IResult CancelDiscovered(Guid id, HttpContext context)
    {
        lock (gate)
        {
            if (Authorized(id, context) is not { Request.RoomName: not null, Profile: null }) return Results.NotFound();
            pending.Remove(id);
            return Results.NoContent();
        }
    }

    public IResult Import(ImportStationProfile input, HttpContext context)
    {
        var device = school.Devices.FirstOrDefault(device => device.Id == input.DeviceId);
        if (device is null || input.Key is not { Length: 48 } key || !key.All(Uri.IsHexDigit) ||
            !StationPairings.Matches(device.KeyHash, key)) return Results.Unauthorized();
        lock (gate)
        {
            Purge();
            if (Occupied(device.Id)) return Results.Conflict();
            if (pairings.HasPairingHistory(device.Id)) return Results.StatusCode(StatusCodes.Status410Gone);
            return pairings.Pair(device.Id, Guid.NewGuid(), context.Connection.RemoteIpAddress?.ToString()) is { } issued
                ? Results.Ok(Profile(device.Id, issued, context)) : Results.Conflict();
        }
    }

    public IResult Unpair(string device, ReleaseStationPairing release, Room room, Management management)
    {
        lock (gate)
        {
            if (!pairings.Unpair(device, release.PairingId)) return Results.Conflict();
            foreach (var id in pending.Where(item => item.Value.Request.DeviceId == device).Select(item => item.Key).ToArray())
                pending.Remove(id);
            room.ReleaseStation(device);
            management.ReleaseStation(device);
            return Results.NoContent();
        }
    }

    private string Origin(HttpContext context)
    {
        if (!managedLan || context.Connection.LocalIpAddress is not { } address) return school.Origin;
        var requestHost = context.Request.Host.Host;
        if (Uri.CheckHostName(requestHost) == UriHostNameType.Dns)
            return new UriBuilder(school.Origin) { Host = requestHost }.Uri.AbsoluteUri;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return new UriBuilder(school.Origin) { Host = address.ToString() }.Uri.AbsoluteUri;
    }

    private AgentConfig Profile(string id, string key, HttpContext context) =>
        new(Origin(context), id, key, CertificateSha256: fingerprint);

    private bool Occupied(string id) => pairings.IsPaired(id) ||
        pending.Values.Any(item => item.Request.DeviceId == id && item.State == "approved");

    private Device? AvailableDevice() => school.Devices.Where(device => StationEnrollment.DeviceId(device.Id) == device.Id &&
            !Occupied(device.Id) && !pending.Values.Any(item => item.Request.DeviceId == device.Id && item.State == "pending"))
        .OrderBy(device => device.Id.Length).ThenBy(device => device.Id, StringComparer.Ordinal).FirstOrDefault();

    private Pending? Authorized(Guid id, HttpContext context)
    {
        Purge();
        return pending.TryGetValue(id, out var item) &&
            AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header) &&
            header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) &&
            header.Parameter is { Length: 64 } secret && Matches(item.Secret, secret) ? item : null;
    }

    private void Purge()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var id in pending.Where(item => item.Value.Request.Expires <= now).Select(item => item.Key).ToArray())
            pending.Remove(id);
    }

    private static bool Matches(string first, string second) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(first), Encoding.UTF8.GetBytes(second));
}
