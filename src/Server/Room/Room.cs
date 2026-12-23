using Classroom.Client;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using System.Net;

namespace Classroom.Server;

sealed record MediaAuth(string? Token, string Action, string Path, string Protocol);

sealed class Room(School school, ActivityStore store, StationPairings pairings)
{
    private sealed record Station(StudentPulse Pulse, string? Student, DateTimeOffset Seen, DirectoryStudent? Profile);
    private sealed record Login(StudentSession Session, DirectoryStudent? Profile, long Seen, bool Confirmed)
    {
        public bool Active => Environment.TickCount64 - Seen < StationGrace.TotalMilliseconds;
    }
    private sealed record Grant(string Path, string Action, DateTimeOffset Expires, string Subject);
    private sealed record FallbackFrame(byte[] Bytes, DateTimeOffset Received);
    private sealed record BroadcastImage(Guid Id, byte[] Bytes, string Owner, DateTimeOffset Received);
    internal const int FallbackImageLimit = 256 * 1024;
    private readonly object gate = new();
    private readonly Dictionary<string, RememberedStation> connectedStations = store.RememberedStations();
    private readonly Dictionary<string, Station> stations = new(StringComparer.Ordinal);
    // Allow a reconnect after a server restart. Only current owners may renew, never historical sessions.
    private readonly Dictionary<string, Login> logins = store.CurrentSessions().ToDictionary(
        item => item.Key, item => new Login(item.Value, null, Environment.TickCount64, true), StringComparer.Ordinal);
    private readonly Dictionary<string, Grant> grants = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> fallbackUntil = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FallbackFrame> fallbackFrames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid> broadcastReaders = new(StringComparer.Ordinal);
    private static readonly HttpClient MediaSessions = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = new("http://127.0.0.1:8889/"), Timeout = TimeSpan.FromSeconds(3) };
    private TaskCompletionSource focusFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ScreenCursor? cursor;
    private DateTimeOffset cursorAt;
    private ViewPlan plan = new([], null, false, false);
    private string? owner;
    private DateTimeOffset leaseExpiry;
    private Dictionary<Guid, BroadcastImage> broadcastImages = [];
    private readonly Dictionary<Guid, BroadcastImage> pendingBroadcastImages = [];
    private Dictionary<string, Guid> broadcastStills = new(StringComparer.Ordinal);

    private bool Active => leaseExpiry > DateTimeOffset.UtcNow;
    private static readonly TimeSpan StationGrace = TimeSpan.FromSeconds(StudentLogin.OfflineGraceSeconds);

    public bool SetPlan(string credential, ViewPlan next)
    {
        var locks = next.Locks ?? [];
        var targets = next.BroadcastTargets;
        var stills = next.BroadcastStills ?? [];
        if (next.Desks is null || next.Desks.Length > school.Devices.Length ||
            next.Desks.Any(id => !school.Devices.Any(d => d.Id == id)) ||
            (next.Focus is { } focus && !next.Desks.Contains(focus)) ||
            ((next.Control || next.NativeResolution) && next.Focus is null) ||
            (!next.Broadcast && (next.BroadcastFullScreen || targets is not null || next.BroadcastSnapshot is not null || stills.Length != 0)) ||
            (targets is not null && (targets.Length == 0 || targets.Length > school.Devices.Length ||
                targets.Distinct(StringComparer.Ordinal).Count() != targets.Length ||
                targets.Any(id => !school.Devices.Any(d => d.Id == id)))) ||
            (stills.Length != 0 && (next.BroadcastSnapshot is not null || stills.Length > school.Devices.Length ||
                stills.Any(still => still is null || still.Snapshot == Guid.Empty ||
                    (targets is null ? !school.Devices.Any(d => d.Id == still.Device) : !targets.Contains(still.Device))) ||
                stills.Select(still => still.Device).Distinct(StringComparer.Ordinal).Count() != stills.Length)) ||
            locks.Length > school.Devices.Length ||
            locks.Any(item => item is null || item.Locks == StationLocks.None ||
                (item.Locks & ~StationLocks.All) != 0 || (item.Restore & ~StationLocks.All) != 0 || item.Expires > DateTimeOffset.UtcNow.AddHours(1.1) || !school.Devices.Any(d => d.Id == item.Device)) ||
            locks.Select(item => item.Device).Distinct(StringComparer.Ordinal).Count() != locks.Length) return false;
        lock (gate)
        {
            if (Active && owner != credential) return false;
            var snapshotIds = stills.Select(still => still.Snapshot).ToHashSet();
            if (next.BroadcastSnapshot is { } shared) snapshotIds.Add(shared);
            var images = new Dictionary<Guid, BroadcastImage>(snapshotIds.Count);
            foreach (var id in snapshotIds)
            {
                if (Active && broadcastImages.TryGetValue(id, out var existing)) images.Add(id, existing);
                else if (pendingBroadcastImages.TryGetValue(id, out var pending) && pending.Owner == credential &&
                    DateTimeOffset.UtcNow - pending.Received < TimeSpan.FromSeconds(30)) images.Add(id, pending);
                else return false;
            }
            broadcastImages = images;
            broadcastStills = stills.ToDictionary(still => still.Device, still => still.Snapshot, StringComparer.Ordinal);
            foreach (var id in snapshotIds) pendingBroadcastImages.Remove(id);
            if (!next.Broadcast) pendingBroadcastImages.Clear();
            if (next.BroadcastSnapshot != plan.BroadcastSnapshot) fallbackFrames.Remove(School.BroadcastPath);
            if (!Active || plan.Focus != next.Focus) NotifyFocusFrame();
            if (!Active || plan.Focus != next.Focus || plan.SeparateCursor != next.SeparateCursor) cursor = null;
            plan = next;
            foreach (var device in fallbackUntil.Keys.Where(id =>
                id == School.BroadcastPath ? !next.Broadcast : !next.Desks.Contains(id)).ToArray())
            {
                fallbackUntil.Remove(device);
                fallbackFrames.Remove(device);
            }
            owner = credential;
            leaseExpiry = DateTimeOffset.UtcNow.AddSeconds(9);
            if (next.Desks.Length == 0 && !next.Broadcast && locks.Length == 0) leaseExpiry = DateTimeOffset.MinValue;
            foreach (var device in broadcastReaders.Keys.Where(device => BroadcastSnapshotFor(device) is not null ||
                !ReceivesBroadcast(device)).ToArray())
                StopBroadcastReader(device);
            return true;
        }
    }

    private static string? CanonicalAddress(IPAddress? address) =>
        (address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address)?.ToString();

    public StationState Pulse(string id, StudentPulse pulse, IPAddress? address)
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            connectedStations.TryGetValue(id, out var previous);
            var station = new RememberedStation(CanonicalAddress(address) ?? previous?.Address,
                StationEnrollment.StationName(pulse.StationName), now,
                pulse.Version?.Display ?? previous?.Version, pulse.Version?.Build ?? previous?.Build);
            if (previous is null || previous.Name != station.Name || previous.Address != station.Address ||
                previous.Version != station.Version || previous.Build != station.Build ||
                previous.LastSeen is not { } last || now - last >= TimeSpan.FromSeconds(30))
            {
                store.RememberStation(id, station);
                connectedStations[id] = station;
            }
            logins.TryGetValue(id, out var login);
            var rejected = pulse.SessionId is not null && login?.Session.Id != pulse.SessionId;
            if (rejected) pulse = pulse with { SessionId = null, Entry = EntryState.Waiting };
            if (login is not null)
            {
                if (pulse.SessionId is not null)
                    logins[id] = login with { Seen = Environment.TickCount64, Confirmed = true };
                // A waiting pulse may already be in flight while the login response is being delivered.
                else if (!rejected && (login.Confirmed || !login.Active))
                    SignOut(id, login.Session.Id);
            }
            stations[id] = pulse.SessionId is null ? new(pulse, null, now, null)
                : new(pulse, login!.Session.User, now, login.Profile);
            var focus = Active && plan.Focus == id;
            var capture = focus ? (plan.NativeResolution && pulse.ExtendedViewer ? "focus-native" : "focus")
                : Active && plan.Desks.Contains(id) ? "preview" : "off";
            var broadcast = ReceivesBroadcast(id);
            var timed = pulse.Workflow ? TimedLock(id, now) : null;
            var locks = pulse.LockControls ? timed?.Locks ?? RequestedLocks(id) : StationLocks.None;
            return new(capture, focus && plan.Control && locks == StationLocks.None, broadcast,
                broadcast && plan.BroadcastFullScreen && pulse.PresentationModes, locks,
                FallbackCapture: WantsFallback(id, DateTimeOffset.UtcNow),
                AdministratorStationName: pairings.AdministratorName(id), SeparateCursor: focus && plan.SeparateCursor,
                LockSeconds: timed?.Expires is { } expires ? Math.Max(1, (int)Math.Ceiling((expires - now).TotalSeconds)) : null,
                RestoreLocks: timed?.Restore ?? StationLocks.None,
                BroadcastSnapshot: broadcast ? BroadcastSnapshotFor(id) : null, SessionRejected: rejected);
        }
    }

    public StudentSession? SignIn(string device, string credential, DirectoryStudent student, CancellationToken stop,
        out string? activeStation)
    {
        lock (gate)
        {
            activeStation = null;
            stop.ThrowIfCancellationRequested();
            if (pairings.Credential(device) != credential) return null;
            var owner = logins.FirstOrDefault(item => item.Value.Session.User == student.StudentCode);
            if (owner.Value is { Active: true })
            {
                if (owner.Key == device) return owner.Value.Session;
                // Resolve the label while the login still belongs to this seat, including recent renames.
                activeStation = pairings.AdministratorName(owner.Key) ?? connectedStations.GetValueOrDefault(owner.Key)?.Name
                    ?? school.Devices.FirstOrDefault(d => d.Id == owner.Key)?.Name ?? owner.Key.ToUpperInvariant();
                return null;
            }
            if (logins.TryGetValue(device, out var current) && current.Active) return null;
            var session = store.SignIn(device, student.StudentCode);
            if (owner.Key is not null) logins.Remove(owner.Key);
            logins[device] = new(session, student, Environment.TickCount64, false);
            return session;
        }
    }

    public void SignOut(string device, string session)
    {
        lock (gate)
        {
            if (!logins.TryGetValue(device, out var current) || current.Session.Id != session) return;
            store.SignOut(device, session);
            logins.Remove(device);
            if (stations.TryGetValue(device, out var station) && station.Pulse.SessionId == session)
                stations[device] = new(station.Pulse with { SessionId = null, Entry = EntryState.Waiting }, null, station.Seen, null);
        }
    }

    public void ReleaseStation(string device)
    {
        lock (gate)
        {
            stations.Remove(device);
            logins.Remove(device);
            connectedStations.Remove(device);
            store.ForgetStation(device);
            fallbackUntil.Remove(device);
            fallbackFrames.Remove(device);
            broadcastStills.Remove(device);
            StopBroadcastReader(device);
            foreach (var token in grants.Where(item => item.Value.Subject == $"device/{device}" ||
                item.Value.Path == School.DevicePath(device)).Select(item => item.Key).ToArray())
                grants.Remove(token);
            bool focused = plan.Focus == device;
            if (focused) NotifyFocusFrame();
            if (focused) cursor = null;
            plan = plan with
            {
                Desks = plan.Desks.Where(id => id != device).ToArray(),
                Focus = focused ? null : plan.Focus,
                Control = !focused && plan.Control,
                NativeResolution = !focused && plan.NativeResolution,
                Locks = plan.Locks?.Where(item => item.Device != device).ToArray(),
                BroadcastTargets = plan.BroadcastTargets?.Where(id => id != device).ToArray()
            };
        }
    }

    public Desk[] Desks()
    {
        lock (gate)
        {
            var onlineSince = DateTimeOffset.UtcNow - StationGrace;
            var paired = pairings.List().ToDictionary(item => item.DeviceId, StringComparer.Ordinal);
            return school.Devices.Where(d => paired.ContainsKey(d.Id)).Select(d =>
            {
                stations.TryGetValue(d.Id, out var station);
                var online = station is not null && station.Seen > onlineSince;
                var now = DateTimeOffset.UtcNow;
                var desktopUnavailable = online && station!.Pulse.DesktopUnavailable;
                var fallback = online && !desktopUnavailable && WantsFallback(d.Id, now) &&
                    fallbackFrames.TryGetValue(d.Id, out var frame) && now - frame.Received < TimeSpan.FromSeconds(2);
                var remembered = connectedStations.GetValueOrDefault(d.Id);
                var pairing = paired[d.Id];
                var name = pairing.AdministratorName ?? remembered?.Name;
                var wakeMac = WakeOnLan.NormalizeMac(pairing.WakeMac ?? d.WakeMac);
                var address = remembered?.Address ??
                    (IPAddress.TryParse(pairing.Address, out var ip) ? CanonicalAddress(ip) : null);
                var version = online ? station!.Pulse.Version : remembered is { Version: { } display, Build: { } build }
                    ? new StationVersion(display, build) : null;
                return new Desk(d.Id, name ?? d.Name,
                    online, online ? station!.Student : null,
                    online && !desktopUnavailable && (station!.Pulse.Video || fallback), online && !fallback ? station!.Pulse.VideoError : null,
                    online ? station!.Profile?.Name : null, online ? station!.Profile?.Classroom : null,
                    online && station!.Pulse.ExtendedViewer, online && station!.Pulse.PresentationModes,
                    online && station!.Pulse.LockControls,
                    online && station!.Pulse.LockControls ? station.Pulse.AppliedLocks : StationLocks.None,
                    online && station!.Pulse.Management, online && station!.Pulse.WebManagement,
                    Management.CanWake(d with { WakeMac = wakeMac }),
                    online && station!.Pulse.WebManagement ? station.Pulse.WebRevision : null,
                    online && station!.Pulse.WebManagement && station.Pulse.WebRuleFailed,
                    online && station!.Pulse.ClassroomWeb,
                    online ? station!.Pulse.Entry : EntryState.Unknown,
                    online && station!.Pulse.NativeWebPolicy,
                    online && station!.Pulse.WallpaperTools,
                    online && station!.Pulse.SignOutTools,
                    online && station!.Pulse.ScreenNotices, address, name, pairing.PairingId, pairing.AdministratorName is not null,
                    online && station!.Pulse.AppPolicyReporting, online ? station!.Pulse.AppPolicyRevision : null,
                    online ? null : station?.Seen ?? remembered?.LastSeen,
                    online && Active && plan.Focus == d.Id && plan.SeparateCursor && station!.Pulse.CursorSeparated,
                    online && Active && plan.Focus == d.Id ? station!.Pulse.OutputVolume : null, online && station!.Pulse.Workflow,
                    LockExpires: TimedLock(d.Id, now)?.Expires, CloseOpenAppsTools: online && station!.Pulse.CloseOpenAppsTools,
                    Version: version, WakeMac: wakeMac, DetectedWakeMac: WakeOnLan.NormalizeMac(station?.Pulse.DetectedWakeMac),
                    DesktopUnavailable: desktopUnavailable, DesktopActions: online && station!.Pulse.DesktopActions,
                    PowerBlock: station?.Pulse.PowerBlock ?? PowerBlockReason.None,
                    WindowsSessionTools: online && SessionInstance(station!.Pulse) is not null,
                    ClipboardTools: online && station!.Pulse.ClipboardTools,
                    LargeFileTransfers: online && station!.Pulse.LargeFileTransfers,
                    ExtendedFileTransfers: online && station!.Pulse.ExtendedFileTransfers,
                    WebIssue: online ? station!.Pulse.WebIssue : null);
            }).ToArray();
        }
    }

    public Guid? WindowsSessionInstance(string device)
    {
        lock (gate) return stations.TryGetValue(device, out var station) && station.Seen > DateTimeOffset.UtcNow - StationGrace
            ? SessionInstance(station.Pulse) : null;
    }

    private static Guid? SessionInstance(StudentPulse pulse) =>
        pulse.Management && !pulse.DesktopUnavailable ? pulse.WindowsSessionInstance : null;

    public bool CanControl(string credential, string device)
    {
        lock (gate) return Active && owner == credential && plan.Control && plan.Focus == device &&
            stations.TryGetValue(device, out var station) && !station.Pulse.DesktopUnavailable &&
            station.Seen > DateTimeOffset.UtcNow.AddSeconds(-4) &&
            (!station.Pulse.LockControls || RequestedLocks(device) == StationLocks.None);
    }

    private DeskLock? TimedLock(string device, DateTimeOffset now) =>
        plan.Locks?.FirstOrDefault(item => item.Device == device && item.Expires > now);

    private StationLocks RequestedLocks(string device)
    {
        if (plan.Locks?.FirstOrDefault(item => item.Device == device) is not { } entry) return StationLocks.None;
        if (entry.Expires > DateTimeOffset.UtcNow) return entry.Locks;
        if (!Active) return StationLocks.None;
        return entry.Expires is null ? entry.Locks : entry.Restore;
    }

    public bool SupportsExtendedInput(string device)
    {
        lock (gate) return stations.TryGetValue(device, out var station) && station.Pulse.ExtendedViewer;
    }

    internal bool SupportsClipboard(string device)
    {
        lock (gate) return stations.TryGetValue(device, out var station) && station.Pulse.ClipboardTools;
    }

    internal bool SupportsSeparateCursor(string device)
    {
        lock (gate) return plan.SeparateCursor && plan.Focus == device &&
            stations.TryGetValue(device, out var station) && station.Pulse.CursorSeparated;
    }

    internal void UpdateCursor(string device, string binding, ScreenCursor next)
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (!Active || !plan.SeparateCursor || plan.Focus != device || pairings.Credential(device) != binding ||
                !stations.TryGetValue(device, out var station) || now - station.Seen > TimeSpan.FromSeconds(4) ||
                RequestedLocks(device).HasFlag(StationLocks.Screen) || now - cursorAt < TimeSpan.FromMilliseconds(20)) return;
            cursor = next;
            cursorAt = now;
        }
    }

    internal IResult ReadCursor(string path, string? token)
    {
        lock (gate)
        {
            if (plan.Focus is not { } focus || !plan.SeparateCursor || School.DevicePath(focus) != path ||
                !AuthorizeMedia(new(token, "read", path, "webrtc"))) return Results.StatusCode(403);
            if (RequestedLocks(focus).HasFlag(StationLocks.Screen)) return Results.NoContent();
            return cursor is { } current && DateTimeOffset.UtcNow - cursorAt < TimeSpan.FromSeconds(2)
                ? Results.Ok(current) : Results.NoContent();
        }
    }

    public void AddChat(string device, string message, bool fromAdministrator = false)
    {
        string? student;
        lock (gate)
            student = stations.GetValueOrDefault(device)?.Student;
        store.AddChat(new(device, student, message, DateTimeOffset.UtcNow, fromAdministrator));
    }

    public MediaTicket? Issue(string role, string subject, MediaRequest request)
    {
        lock (gate)
        {
            if (!Allowed(role, subject, request.Path, request.Action)) return null;
            var now = DateTimeOffset.UtcNow;
            foreach (var key in grants.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToArray())
                grants.Remove(key);
            var token = School.Secret();
            grants[token] = new(request.Path, request.Action, now.AddSeconds(25), $"{role}/{subject}");
            return new(request.Path, token);
        }
    }

    public bool AuthorizeMedia(MediaAuth request)
    {
        lock (gate)
        {
            if (request.Token is null || request.Protocol != "webrtc" ||
                !grants.TryGetValue(request.Token, out var grant) || grant.Expires <= DateTimeOffset.UtcNow ||
                grant.Path != request.Path || grant.Action != request.Action) return false;
            var slash = grant.Subject.IndexOf('/');
            return Allowed(grant.Subject[..slash], grant.Subject[(slash + 1)..], request.Path, request.Action);
        }
    }

    internal void RegisterBroadcastReader(string? token, Guid session)
    {
        lock (gate)
        {
            if (token is not null && grants.TryGetValue(token, out var grant) &&
                grant.Subject.StartsWith("device/", StringComparison.Ordinal) &&
                AuthorizeMedia(new(token, "read", School.BroadcastPath, "webrtc")) &&
                BroadcastSnapshotFor(grant.Subject["device/".Length..]) is null)
            {
                var device = grant.Subject["device/".Length..];
                StopBroadcastReader(device);
                broadcastReaders[device] = session;
            }
            else _ = CloseBroadcastReader(session);
        }
    }

    private void StopBroadcastReader(string device)
    {
        if (broadcastReaders.Remove(device, out var session)) _ = CloseBroadcastReader(session);
    }

    private static async Task CloseBroadcastReader(Guid session)
    {
        try
        {
            using var response = await MediaSessions.DeleteAsync($"teacher/whep/{session:D}");
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
    }

    internal async Task<IResult> RequestFallback(string path, string? token, HttpContext context)
    {
        var response = CheckFallback(path, token, context, context.Request.Query["next"] == "1", out var nextFrame);
        if (response is not null) return response;
        try { await nextFrame!.WaitAsync(TimeSpan.FromMilliseconds(240), context.RequestAborted); }
        catch (TimeoutException) { }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.NoContent(); }
        return CheckFallback(path, token, context, false, out _)!;
    }

    private IResult? CheckFallback(string path, string? token, HttpContext context, bool wait, out Task? nextFrame)
    {
        var id = path == School.BroadcastPath ? path : path.StartsWith("desk-", StringComparison.Ordinal) ? path[5..] : "";
        nextFrame = null;
        lock (gate)
        {
            if (!AuthorizeMedia(new(token, "read", path, "webrtc"))) return Results.StatusCode(403);
            if (id == School.BroadcastPath && BroadcastSnapshotFor(grants[token!].Subject["device/".Length..]) is { } frozen &&
                broadcastImages.TryGetValue(frozen, out var snapshot))
                return Results.Bytes(snapshot.Bytes, "image/jpeg");
            var now = DateTimeOffset.UtcNow;
            fallbackUntil[id] = now.AddSeconds(3);
            var usable = fallbackFrames.TryGetValue(id, out var frame) && now - frame.Received < TimeSpan.FromSeconds(2);
            if (usable)
            {
                var version = $"\"{frame!.Received.UtcTicks:x}\"";
                if (context.Request.Headers.IfNoneMatch != version)
                {
                    context.Response.Headers.ETag = version;
                    return Results.Bytes(frame.Bytes, "image/jpeg");
                }
                if (!wait || id != plan.Focus) context.Response.Headers.ETag = version;
            }
            if (wait && id == plan.Focus)
            {
                nextFrame = focusFrame.Task;
                return null;
            }
            return usable ? Results.StatusCode(304) : Results.NoContent();
        }
    }

    internal bool AcceptsFallback(string device, string? teacher = null)
    {
        lock (gate) return (teacher is null || teacher == owner) && WantsFallback(device, DateTimeOffset.UtcNow);
    }

    internal bool StoreBroadcastSnapshot(string teacher, Guid id, byte[] bytes)
    {
        lock (gate)
        {
            if (id == Guid.Empty || Active && (owner != teacher || !plan.Broadcast)) return false;
            if (Active && broadcastImages.ContainsKey(id)) return true;
            var now = DateTimeOffset.UtcNow;
            foreach (var expired in pendingBroadcastImages.Where(entry => now - entry.Value.Received >= TimeSpan.FromSeconds(30)).ToArray())
                pendingBroadcastImages.Remove(expired.Key);
            if (pendingBroadcastImages.Count >= school.Devices.Length + 2 && !pendingBroadcastImages.ContainsKey(id)) return false;
            pendingBroadcastImages[id] = new(id, bytes, teacher, now);
            return true;
        }
    }

    internal byte[]? ReadBroadcastSnapshot(string device, Guid id)
    {
        lock (gate) return ReceivesBroadcast(device) && BroadcastSnapshotFor(device) == id &&
            broadcastImages.TryGetValue(id, out var image) ? image.Bytes : null;
    }

    internal void AcceptFallback(string device, byte[] bytes, string? teacher = null)
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            var focused = plan.Focus == device;
            var minimumInterval = focused ? 65 : 200;
            if ((teacher is null || teacher == owner) && WantsFallback(device, now) &&
                (!fallbackFrames.TryGetValue(device, out var last) || now - last.Received >= TimeSpan.FromMilliseconds(minimumInterval)))
            {
                fallbackFrames[device] = new(bytes, now);
                if (focused) NotifyFocusFrame();
            }
        }
    }

    private void NotifyFocusFrame()
    {
        var current = focusFrame;
        focusFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
        current.TrySetResult();
    }

    private bool WantsFallback(string device, DateTimeOffset now) =>
        Active && (device == School.BroadcastPath ? plan.Broadcast && plan.BroadcastSnapshot is null : plan.Desks.Contains(device)) &&
        fallbackUntil.TryGetValue(device, out var until) && until > now;

    private bool ReceivesBroadcast(string device) =>
        Active && plan.Broadcast && (plan.BroadcastTargets is null || plan.BroadcastTargets.Contains(device, StringComparer.Ordinal));

    private Guid? BroadcastSnapshotFor(string device) =>
        broadcastStills.TryGetValue(device, out var snapshot) ? snapshot : plan.BroadcastSnapshot;

    private bool Allowed(string role, string subject, string path, string action)
    {
        if (!Active) return false;
        if (role == "teacher")
            return subject == owner && (action == "publish" && plan.Broadcast && path == School.BroadcastPath ||
                action == "read" && plan.Desks.Any(d => School.DevicePath(d) == path));
        return role == "device" && (action == "read" && path == School.BroadcastPath && ReceivesBroadcast(subject) ||
            action == "publish" && path == School.DevicePath(subject) && plan.Desks.Contains(subject));
    }
}

[Authorize(Roles = "device")]
sealed class StationsHub(Room room) : Hub
{
    internal static string Group(string device, string credential) => $"{device}/{credential}";

    public override async Task OnConnectedAsync()
    {
        if (Context.UserIdentifier is { } id && Context.User?.FindFirst("credential")?.Value is { } credential)
            await Groups.AddToGroupAsync(Context.ConnectionId, Group(id, credential));
        await base.OnConnectedAsync();
    }

    public void PublishCursor(ScreenCursor? cursor)
    {
        if (cursor?.Valid() == true && Context.UserIdentifier is { } id &&
            Context.User?.FindFirst("credential")?.Value is { } binding)
            room.UpdateCursor(id, binding, cursor);
    }
}
