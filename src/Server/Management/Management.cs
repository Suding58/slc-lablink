using System.Buffers;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Diagnostics;
using StorageFile = System.IO.File;
using Classroom.Client;
using Microsoft.AspNetCore.Http.Features;

namespace Classroom.Server;

sealed partial class Management(School school, Room room) : IDisposable
{
    private sealed record Work(DeviceTask Task, string Device, string Status, string Detail,
        DateTimeOffset Created, DateTimeOffset Deadline, Guid Batch, SharedFile? File = null,
        LanUpdateMode? UpdateMode = null, long UpdateOrder = 0, DateTimeOffset? Started = null, DateTimeOffset? Finished = null);
    private sealed class SharedFile(FileStream stream, long size)
    {
        private int references = 1;

        public FileStream Stream => stream;
        public long Length => size;
        public FileStream OpenRead() => new(stream.Name, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);

        public void Retain() => Interlocked.Increment(ref references);

        public void Release()
        {
            if (Interlocked.Decrement(ref references) != 0) return;
            stream.Dispose();
        }
    }

    private long unwrittenTransferBytes;
    // Allow for a five-minute download, the startup probe and service rollback.
    private static readonly TimeSpan UpdateTimeout = TimeSpan.FromMinutes(12);
    private readonly Dictionary<Guid, Work> work = [];
    private readonly Dictionary<string, (StationInventory Value, DateTimeOffset Seen)> inventories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (FirewallReport Value, DateTimeOffset Seen)> firewall = new(StringComparer.Ordinal);
    private readonly string policyPath = Path.ChangeExtension(school.Data, ".access.json");
    private Dictionary<string, AccessSettings> policies = ReadPolicies(school);
    private readonly Dictionary<string, (AccessSettings Rule, DateTimeOffset Expires)> timedWeb = new(StringComparer.Ordinal);
    private sealed class WebChange
    {
        internal Guid Token { get; } = Guid.NewGuid();
        internal TaskCompletionSource Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly Dictionary<string, WebChange> webChanges = new(StringComparer.Ordinal);

    private void SignalWebChange(string id)
    {
        if (webChanges.Remove(id, out var change)) change.Signal.TrySetResult();
    }

    public async Task<bool> WaitForWebChange(string id, Guid since, CancellationToken stop)
    {
        Task signal;
        lock (gate)
        {
            if (!webChanges.TryGetValue(id, out var change) || change.Token != since) return true;
            signal = change.Signal.Task;
        }
        try { await signal.WaitAsync(TimeSpan.FromMilliseconds(2500), stop); }
        catch (TimeoutException) { return false; }
        return true;
    }

    private AccessSettings EffectivePolicy(string id)
    {
        var basePolicy = policies.GetValueOrDefault(id, AccessSettings.Open);
        return timedWeb.TryGetValue(id, out var temporary) && temporary.Expires > DateTimeOffset.UtcNow
            ? basePolicy.ChangeWeb(temporary.Rule) with { WebEnabled = true } : basePolicy;
    }

    private WebPolicyLease? Lease(string id) =>
        timedWeb.TryGetValue(id, out var item) && item.Expires > DateTimeOffset.UtcNow
            ? new(item.Expires, policies.GetValueOrDefault(id, AccessSettings.Open).Effective()) : null;

    public DateTimeOffset? WebExpiry(string id)
    {
        lock (gate) return Lease(id)?.Expires;
    }

    public FirewallPolicyLease FirewallPolicy(string id)
    {
        lock (gate)
        {
            var lease = Lease(id);
            var policy = EffectivePolicy(id).Effective();
            if (!webChanges.TryGetValue(id, out var change)) webChanges[id] = change = new WebChange();
            return new(policy.Web == AccessMode.BlockAll, lease?.Expires,
                lease?.Restore.Web == AccessMode.BlockAll, PendingWebLog(id, WebLogSource.Firewall),
                BrowserOnly(policy), lease is null ? null : BrowserOnly(lease.Restore),
                Firewall(id)?.BrowserService == true ? PendingWebLog(id, WebLogSource.Browser) : null, change.Token);
        }

        static AccessSettings BrowserOnly(AccessSettings policy) =>
            new(policy.Web, policy.WebList(policy.Web), AccessMode.Open, []);
    }
    private readonly Queue<AudioFrame> audio = new();
    private readonly object gate = new();
    private string? listener;
    private string? audioDevice;
    private DateTimeOffset audioExpiry;
    private long audioSequence;
    private long updateOrder;

    public void ReleaseStation(string device)
    {
        lock (gate)
        {
            inventories.Remove(device);
            timedWeb.Remove(device);
            SignalWebChange(device);
            firewall.Remove(device);
            webLogs.Remove(device);
            foreach (var id in work.Where(item => item.Value.Device == device).Select(item => item.Key).ToArray())
                work.Remove(id);
            if (audioDevice == device)
            {
                audio.Clear();
                listener = audioDevice = null;
                audioExpiry = default;
            }
        }
    }

    private bool Targets(string[]? devices) => devices is { Length: > 0 } && devices.Length <= school.Devices.Length &&
        devices.Distinct(StringComparer.Ordinal).Count() == devices.Length &&
        devices.All(id => school.Devices.Any(known => known.Id == id));

    public IResult SetPolicy(PolicyRequest request)
    {
        if (!Targets(request.Devices) || request.WebOnly && request.AppsOnly ||
            request.DurationSeconds is not null && (!request.WebOnly || request.Enabled != true || request.DurationSeconds is < 10 or > 3600) ||
            (request.Enabled is not null && request.WebOnly == request.AppsOnly) ||
            (request.Enabled != false && request.Settings?.Valid() != true) ||
            (request.Enabled == true && (request.WebOnly ? request.Settings!.Web : request.Settings!.Apps) == AccessMode.Open))
            return Results.BadRequest();
        lock (gate)
        {
            if (request.DurationSeconds is { } duration)
            {
                var deadline = DateTimeOffset.UtcNow.AddSeconds(duration);
                foreach (var id in request.Devices)
                {
                    timedWeb[id] = (request.Settings!, deadline);
                    SignalWebChange(id);
                }
                return Results.NoContent();
            }
            var next = new Dictionary<string, AccessSettings>(policies, StringComparer.Ordinal);
            foreach (var id in request.Devices)
            {
                var current = next.GetValueOrDefault(id, AccessSettings.Open);
                if (!request.AppsOnly)
                {
                    if (request.Enabled != false) current = current.ChangeWeb(request.Settings!);
                    current = current with { WebEnabled = request.Enabled };
                }
                if (!request.WebOnly)
                {
                    if (request.Enabled != false) current = current.ChangeApps(request.Settings!);
                    current = current with { AppsEnabled = request.Enabled };
                }
                next[id] = current;
            }
            var temp = policyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                StorageFile.WriteAllText(temp, JsonSerializer.Serialize(next, Config.Json));
                StorageFile.Move(temp, policyPath, overwrite: true);
                policies = next;
                if (!request.AppsOnly)
                    foreach (var id in request.Devices)
                    {
                        timedWeb.Remove(id);
                        SignalWebChange(id);
                    }
            }
            finally { if (StorageFile.Exists(temp)) StorageFile.Delete(temp); }
        }
        return Results.NoContent();
    }

    private static Dictionary<string, AccessSettings> ReadPolicies(School school)
    {
        var path = Path.ChangeExtension(school.Data, ".access.json");
        if (!StorageFile.Exists(path)) return new(StringComparer.Ordinal);
        using var input = StorageFile.OpenRead(path);
        var saved = JsonSerializer.Deserialize<Dictionary<string, AccessSettings>>(input, Config.Json);
        return (saved ?? []).Where(entry => entry.Value?.Valid() == true &&
            school.Devices.Any(device => device.Id == entry.Key)).ToDictionary(StringComparer.Ordinal);
    }

    public AccessSettings Policy(string id)
    {
        lock (gate) return EffectivePolicy(id);
    }

    public Dictionary<string, AccessSettings> SavedPolicies()
    {
        lock (gate) return policies.Keys.Concat(timedWeb.Keys).Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, EffectivePolicy, StringComparer.Ordinal);
    }

    public void ReportFirewall(string id, FirewallReport report)
    {
        lock (gate) firewall[id] = (report, DateTimeOffset.UtcNow);
    }

    private FirewallReport? Firewall(string id)
    {
        lock (gate) return firewall.TryGetValue(id, out var entry) &&
            entry.Seen > DateTimeOffset.UtcNow.AddSeconds(-12) ? entry.Value : null;
    }

    public DevicePolicyStatus[] PolicyStatuses()
    {
        var desks = room.Desks();
        lock (gate) return desks.Select(desk =>
        {
            var policy = EffectivePolicy(desk.Id).Effective();
            var apps = !desk.Online ? "offline" : !desk.AppPolicyReporting ? "unreported" :
                !string.Equals(desk.AppPolicyRevision, policy.ApplicationRevision(), StringComparison.OrdinalIgnoreCase) ? "pending" :
                policy.Apps == AccessMode.Open ? "open" : "applied";
            var web = WebStatus(desk, policy);
            return new DevicePolicyStatus(desk.Id, web.Status, apps, Lease(desk.Id)?.Expires, web.Issue);
        }).ToArray();
    }

    public DeviceWebStatus[] WebStatuses() => room.Desks()
        .Select(desk => new DeviceWebStatus(desk.Id, WebStatus(desk, Policy(desk.Id).Effective()).Status)).ToArray();

    private (string Status, WebPolicyIssue? Issue) WebStatus(Desk desk, AccessSettings policy)
    {
        if (!desk.Online) return ("offline", null);
        var firewall = Firewall(desk.Id);
        var revision = BrowserRules.From(policy).Revision;
        var revisionMatches = string.Equals(desk.WebRevision, revision, StringComparison.OrdinalIgnoreCase);
        var serviceBrowser = firewall?.BrowserService == true;
        var browserReady = serviceBrowser
            ? string.Equals(firewall?.BrowserRevision, revision, StringComparison.OrdinalIgnoreCase)
            : desk.NativeWebPolicy && revisionMatches;
        var browserIssue = serviceBrowser ? firewall?.BrowserIssue : desk.WebIssue;
        var browserFailed = serviceBrowser ? browserIssue is not null : desk.WebRuleFailed;
        if (policy.Web == AccessMode.BlockAll)
            return firewall switch
            {
                { Failed: true, RequestedBlock: not false } => ("firewall-failed", firewall.Issue),
                { Applied: true } => ("firewall-applied", null),
                _ when browserReady && browserFailed => ("failed", browserIssue),
                _ when browserReady => ("native-only", null),
                _ => ("firewall-pending", null)
            };
        if (firewall is { Failed: true, RequestedBlock: not true }) return ("firewall-failed", firewall.Issue);
        if (firewall is { Applied: true }) return ("firewall-pending", null);
        if (policy.Web is AccessMode.AllowOnly or AccessMode.BlockListed &&
            string.Equals(firewall?.FilterRevision, revision, StringComparison.OrdinalIgnoreCase))
            return browserFailed ? ("filter-partial", browserIssue) : ("filter-applied", null);
        if (serviceBrowser)
            return !browserReady ? ("pending", null) : browserFailed ? ("failed", browserIssue) :
                (policy.Web == AccessMode.Open ? "open" : "native-written", null);

        var status = desk.ClassroomWeb && policy.Web == AccessMode.Open ? "classroom-open" :
            desk.ClassroomWeb && !desk.WebManagement ? "open-classroom" :
            !desk.WebManagement ? "disconnected" :
            !revisionMatches ? "pending" :
            desk.WebRuleFailed ? "failed" : policy.Web == AccessMode.Open ? "open" :
            desk.NativeWebPolicy ? "native-written" :
            desk.ClassroomWeb ? "classroom-applied" : "applied";
        return (status, status != "failed" ? null : desk.WebIssue == WebPolicyIssue.BrowserPermission
            ? firewall?.BrowserIssue ?? WebPolicyIssue.BrowserServiceUnavailable : desk.WebIssue);
    }

    public IResult Send(ActionRequest request)
    {
        if (!Targets(request.Devices) || !Valid(request) || (request.UpdateMode is { } mode &&
            (request.Kind != DeviceAction.UpdateProgram || !Enum.IsDefined(mode))) ||
            (request.ExpectedUpdateBuild is { } expected &&
                (request.Kind != DeviceAction.UpdateProgram || !LanRelease.IsThreePartVersion(expected)))) return Results.BadRequest();
        if (request.Kind == DeviceAction.Wake)
        {
            var pending = new List<(Guid Id, Device Device, string? Address)>();
            var paired = room.Desks().ToDictionary(desk => desk.Id);
            var batch = Guid.NewGuid();
            lock (gate)
            {
                Sweep();
                foreach (var id in request.Devices)
                {
                    if (work.Values.Any(item => item.Device == id && item.Task.Kind == DeviceAction.Wake && item.Status == "sent"))
                        continue;
                    if (Add(id, request.Kind, null, null, null, "sent", "กำลังส่งคำสั่งเปิดเครื่อง", batch) is { } job)
                    {
                        var device = school.Devices.First(item => item.Id == id);
                        var desk = paired.GetValueOrDefault(id);
                        pending.Add((job, device with { WakeMac = desk?.WakeMac ?? device.WakeMac }, desk?.Address));
                    }
                }
            }
            foreach (var (id, device, address) in pending) _ = CompleteWake(id, device, address);
            return Results.NoContent();
        }
        return Queue(request.Devices, request.Kind, request.Text, request.Value, updateMode: request.UpdateMode,
            expectedUpdateBuild: request.ExpectedUpdateBuild);
    }

    private async Task CompleteWake(Guid id, Device device, string? address)
    {
        var (sent, detail) = await PowerOn(device, address, CancellationToken.None);
        lock (gate)
            if (work.TryGetValue(id, out var item))
                work[id] = item with { Status = sent ? "submitted" : "failed", Detail = detail };
    }

    private static bool Valid(ActionRequest request) => request.Kind switch
    {
        DeviceAction.OpenWeb => AccessSettings.WebUri(request.Text) is not null,
        DeviceAction.OpenApp => AccessSettings.ValidApp(request.Text),
        DeviceAction.SetVolume => request.Value is >= 0 and <= 100,
        DeviceAction.AdjustVolume => request.Value is >= -50 and <= 50 and not 0,
        DeviceAction.SetMute => request.Value is 0 or 1,
        DeviceAction.SignOut or DeviceAction.CloseOpenApps or DeviceAction.UpdateProgram or
            DeviceAction.ForceCloseOpenApps or DeviceAction.ShowDesktop or
            DeviceAction.DisconnectWindowsSession or DeviceAction.LogOffWindowsSession =>
            request.Text is null && request.Value is null,
        DeviceAction.Wake or DeviceAction.AllowGuest => true,
        _ => false
    };

    public Task<IResult> Upload(HttpContext context) => Upload(context, DeviceAction.ReceiveFile);

    public Task<IResult> UploadFromClipboard(HttpContext context, Func<bool> stillControlling) =>
        Upload(context, DeviceAction.ReceiveFile, stillControlling);

    public Task<IResult> UploadWallpaper(HttpContext context) => Upload(context, DeviceAction.SetWallpaper);

    private async Task<IResult> Upload(HttpContext context, DeviceAction kind, Func<bool>? stillControlling = null)
    {
        var name = context.Request.Query["name"].ToString();
        var devices = context.Request.Query["device"].Select(value => value ?? "").ToArray();
        var folder = context.Request.Query["folder"].ToString();
        var subfolder = context.Request.Query["subfolder"].ToString();
        FileDestination? destination = null;
        if (folder.Length > 0 || subfolder.Length > 0)
        {
            if (kind != DeviceAction.ReceiveFile) return Results.BadRequest();
            if (!Enum.TryParse<DeliveryRoot>(folder, ignoreCase: true, out var root)) return Results.BadRequest();
            destination = new FileDestination(root, subfolder);
            if (destination.Parts() is null) return Results.BadRequest();
        }
        if (!Targets(devices) || !ManagementLimits.ValidFilename(name) ||
            kind == DeviceAction.SetWallpaper && !ManagementLimits.ValidWallpaper(name) ||
            context.Request.ContentLength is not > 0)
            return Results.BadRequest();
        var size = context.Request.ContentLength.Value;
        if (kind != DeviceAction.ReceiveFile && size > ManagementLimits.MaxFileBytes) return Results.StatusCode(413);
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = size;
        SharedFile? file = null;
        long remaining = 0;
        byte[]? buffer = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(ManagementLimits.TransferTimeout(size));
        try
        {
            var spool = Path.GetTempPath();
            lock (gate)
            {
                Sweep();
                if (size > ManagementLimits.FreeTransferBytes(spool) - Interlocked.Read(ref unwrittenTransferBytes))
                    return Results.StatusCode(507);
                Interlocked.Add(ref unwrittenTransferBytes, size);
                remaining = size;
            }
            var path = Path.Combine(spool, $"slc-transfer-{Guid.NewGuid():N}.tmp");
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete,
                1, FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
            file = new SharedFile(stream, size);
            buffer = ArrayPool<byte>.Shared.Rent(65536);
            while (remaining > 0)
            {
                var chunk = buffer.AsMemory(0, (int)Math.Min(65536, remaining));
                await context.Request.Body.ReadExactlyAsync(chunk, timeout.Token);
                await file.Stream.WriteAsync(chunk, timeout.Token);
                remaining -= chunk.Length;
                Interlocked.Add(ref unwrittenTransferBytes, -chunk.Length);
            }
            await stream.FlushAsync(timeout.Token);
            if (stillControlling is not null && !stillControlling()) return Results.Forbid();
            return Queue(devices, kind, name, size <= ManagementLimits.PreviousTransferLimit ? (int)size : null,
                file, destination);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            return Results.StatusCode(408);
        }
        catch (EndOfStreamException)
        {
            return Results.BadRequest();
        }
        catch (IOException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(507);
        }
        finally
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
            Interlocked.Add(ref unwrittenTransferBytes, -remaining);
            file?.Release();
        }
    }

    private IResult Queue(string[] devices, DeviceAction kind, string? text, int? value, SharedFile? file = null,
        FileDestination? destination = null, LanUpdateMode? updateMode = null, string? expectedUpdateBuild = null)
    {
        var online = room.Desks().Where(desk => desk.Online).ToDictionary(desk => desk.Id);
        var sessionAction = DeviceTask.ManagesWindowsSession(kind);
        var release = kind == DeviceAction.UpdateProgram ? LanReleases.Current("student") : null;
        if (expectedUpdateBuild is not null && release?.Version != expectedUpdateBuild) return Results.Conflict();
        var batch = Guid.NewGuid();
        lock (gate)
        {
            Sweep();
            if (work.Count + devices.Length > 600)
                return Results.StatusCode(429);
            foreach (var id in devices)
            {
                online.TryGetValue(id, out var desk);
                string? issue = desk is null ? "เครื่องออฟไลน์ขณะส่งคำสั่ง"
                    : !desk.Management ? "เครื่องออนไลน์ แต่ยังไม่รองรับคำสั่ง" : null;
                Guid? windowsSession = null;
                if (issue is null && sessionAction)
                {
                    windowsSession = room.WindowsSessionInstance(id);
                    if (windowsSession is null) issue = "ไม่พบเซสชัน Windows ระยะไกลที่จัดการได้";
                    else if (work.Values.Any(item => item.Device == id && item.Task.WindowsSessionInstance == windowsSession &&
                        item.Status is "queued" or "sent"))
                        issue = "เซสชันนี้มีคำสั่ง Windows ที่รอดำเนินการอยู่แล้ว";
                }
                if (issue is null && kind == DeviceAction.AllowGuest && desk!.Entry != EntryState.Waiting)
                    issue = "เครื่องยังไม่อยู่ที่หน้าใส่เลขประจำตัว";
                if (issue is null && kind == DeviceAction.SetWallpaper && !desk!.WallpaperTools)
                    issue = $"อัปเดต {ProductIdentity.StudentDisplayName} เพื่อรองรับการเปลี่ยนพื้นหลัง";
                if (issue is null && kind == DeviceAction.ReceiveFile && file is not null && !desk!.CanReceiveFile(file.Length))
                    issue = file.Length > ManagementLimits.PreviousTransferLimit
                        ? "อัปเดตโปรแกรมบนเครื่องผู้ใช้เพื่อรับไฟล์เกิน 1 GiB"
                        : "อัปเดตโปรแกรมบนเครื่องผู้ใช้เพื่อรับไฟล์เกิน 10 MiB";
                if (issue is null && kind == DeviceAction.SignOut && !desk!.SignOutTools)
                    issue = $"อัปเดต {ProductIdentity.StudentDisplayName} เพื่อรองรับคำสั่งออกจากระบบ";
                if (issue is null && kind == DeviceAction.CloseOpenApps && !desk!.CloseOpenAppsTools)
                    issue = $"อัปเดต {ProductIdentity.StudentDisplayName} เพื่อรองรับคำสั่งปิดโปรแกรมที่เปิดอยู่";
                if (issue is null && kind is DeviceAction.ForceCloseOpenApps or DeviceAction.ShowDesktop)
                {
                    if (!desk!.DesktopActions) issue = $"อัปเดต {ProductIdentity.StudentDisplayName} เพื่อใช้คำสั่งนี้";
                    else if (desk.DesktopUnavailable) issue = "Windows พักการเข้าถึงเดสก์ท็อป";
                    else if (kind == DeviceAction.ShowDesktop && desk.AppliedLocks.HasFlag(StationLocks.Screen))
                        issue = "เครื่องถูกล็อกหน้าจออยู่";
                }
                if (issue is null && kind == DeviceAction.UpdateProgram)
                {
                    if (release is null) issue = "ยังไม่มีชุดอัปเดตสำหรับเครื่องผู้ใช้ที่เผยแพร่ผ่าน LAN";
                    else if (desk!.Version is not { RemoteUpdate: true } installed)
                        issue = "ติดตั้งรุ่นที่รองรับอัปเดตจากผู้ดูแลบนเครื่องนี้ก่อน";
                    else if (release.FullStation && !installed.UpdateService)
                        issue = "ต้องติดตั้ง SLC LabLink Update Service ครั้งแรก · เปิดตัวติดตั้งแล้วเลือกซ่อมแซมผู้ใช้";
                    else if (Version.Parse(installed.Build) >= Version.Parse(release.Version))
                    {
                        var detail = installed.Build == release.Version
                            ? $"ติดตั้ง v{installed.Display} (บิลด์ {installed.Build}) อยู่แล้ว"
                            : $"เครื่องผู้ใช้ v{installed.Display} (บิลด์ {installed.Build}) ใหม่กว่าชุด LAN v{release.PublicVersion} (บิลด์ {release.Version})";
                        Add(id, kind, null, null, null, "done", detail, batch);
                        continue;
                    }
                    else if (work.Values.Any(item => item.Device == id && item.Task.Kind == kind && item.Status is "queued" or "sent"))
                        continue;
                }
                var inventory = CurrentInventory(id);
                if (issue is null && destination is { } target &&
                    inventory?.Folders.Any(folder => folder.Root == target.Root) != true)
                    issue = "เครื่องยังไม่รองรับหรือไม่พบโฟลเดอร์นี้";
                if (issue is null && kind == DeviceAction.OpenApp && text?.StartsWith("app.", StringComparison.OrdinalIgnoreCase) == true &&
                    inventory?.Programs.Any(app => string.Equals(app.Id, text, StringComparison.OrdinalIgnoreCase)) != true)
                    issue = "ไม่พบโปรแกรมนี้ในรายการของเครื่อง";
                var eligible = issue is null;
                if (eligible && kind == DeviceAction.SetVolume && work.Values.FirstOrDefault(item =>
                    item.Device == id && item.Status == "queued" && item.Task.Kind == DeviceAction.SetVolume) is { } queued)
                {
                    work[queued.Task.Id] = queued with
                    {
                        Task = queued.Task with { Value = value },
                        Deadline = DateTimeOffset.UtcNow.AddSeconds(25),
                    };
                    continue;
                }
                Add(id, kind, release?.Version ?? text, value, eligible ? file : null,
                    eligible ? "queued" : desk is null ? "offline" : "failed",
                    issue ?? (kind == DeviceAction.UpdateProgram ? "รอคิวอัปเดต" : "รอเครื่องรับคำสั่ง"), batch, destination,
                    kind == DeviceAction.UpdateProgram ? updateMode ?? LanUpdateMode.Parallel : null, windowsSession);
            }
            if (kind == DeviceAction.UpdateProgram) AdvanceUpdates(DateTimeOffset.UtcNow);
            return Results.Ok(true);
        }
    }

    private Guid? Add(string device, DeviceAction kind, string? text, int? value, SharedFile? file, string status, string detail, Guid batch,
        FileDestination? destination = null, LanUpdateMode? updateMode = null, Guid? windowsSession = null)
    {
        if (work.Count >= 600 && work.Values.Where(item => item.Status is not ("queued" or "sent"))
            .MinBy(item => item.Created) is { } oldest) work.Remove(oldest.Task.Id);
        if (work.Count >= 600) return null;
        var task = new DeviceTask(Guid.NewGuid(), kind, text, value, destination, windowsSession,
            FileBytes: file is { Length: > ManagementLimits.PreviousTransferLimit } ? file.Length : null);
        var now = DateTimeOffset.UtcNow;
        var deadline = updateMode is not null && status == "queued"
            ? DateTimeOffset.MaxValue : now + (kind == DeviceAction.ReceiveFile && file is not null
                ? TimeSpan.FromMinutes(20) : TimeSpan.FromSeconds(file is null ? 25 : 90));
        file?.Retain();
        work.Add(task.Id, new(task, device, status, detail, now, deadline, batch, file, updateMode,
            updateMode is null ? 0 : ++updateOrder));
        return task.Id;
    }

    public StationManagement Take(string device)
    {
        lock (gate)
        {
            Sweep();
            var now = DateTimeOffset.UtcNow;
            DeviceTask[] tasks = [];
            if (work.Values.Where(item => item.Device == device && item.Status == "queued" &&
                item.Deadline != DateTimeOffset.MaxValue).MinBy(item => item.Created) is { } pending)
            {
                if (pending.Task.WindowsSessionInstance is { } expected && room.WindowsSessionInstance(device) != expected)
                    work[pending.Task.Id] = pending with { Status = "failed", Detail = "เซสชัน Windows เปลี่ยนหรือปิดไปแล้ว" };
                else
                {
                    work[pending.Task.Id] = pending.UpdateMode is not null
                        ? pending with { Status = "sent", Started = now, Deadline = now + UpdateTimeout, Detail = "เครื่องกำลังดาวน์โหลดและติดตั้งอัปเดต" }
                        : pending with { Status = "sent", Detail = "เครื่องรับคำสั่งแล้ว รอผล",
                            Deadline = pending.Task.Kind == DeviceAction.ReceiveFile && pending.File is { } transfer
                                ? now + ManagementLimits.TransferTimeout(transfer.Length) : pending.Deadline };
                    tasks = [pending.Task];
                }
            }
            var firewallReport = Firewall(device);
            var serviceWebPolicy = firewallReport?.BrowserService == true;
            return new(Policy(device).Effective(), tasks, Listening(device),
                CurrentInventory(device) is null, Lease(device),
                serviceWebPolicy ? null : PendingWebLog(device, WebLogSource.Browser), serviceWebPolicy,
                serviceWebPolicy && firewallReport!.BrowserIssue is null ? firewallReport.BrowserRevision : null);
        }
    }

    private StationInventory? CurrentInventory(string device) =>
        inventories.TryGetValue(device, out var stored) && stored.Seen > DateTimeOffset.UtcNow.AddSeconds(-75)
            ? stored.Value : null;

    public IResult Inventory(string device)
    {
        if (!room.Desks().Any(desk => desk.Id == device && desk.Online && desk.Management)) return Results.NotFound();
        lock (gate) return CurrentInventory(device) is { } current ? Results.Ok(current) : Results.NotFound();
    }

    public bool SetInventory(string device, StationInventory inventory)
    {
        static bool Display(string? value, int max) => value is { Length: > 0 } && value.Length <= max && !value.Any(char.IsControl);
        if (inventory.Folders is not { Length: <= 4 } || inventory.Programs is not { Length: <= 150 } ||
            inventory.Folders.Any(folder => folder is null || !Enum.IsDefined(folder.Root) || !Display(folder.Path, 400)) ||
            inventory.Programs.Any(program => program is null || !AccessSettings.ValidApp(program.Id) ||
                !Display(program.Name, 150) || !Display(program.Path, 400) ||
                program.ProcessName is not null && !AccessSettings.ValidApp(program.ProcessName)) ||
            inventory.Folders.Select(folder => folder.Root).Distinct().Count() != inventory.Folders.Length ||
            inventory.Programs.Select(program => program.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != inventory.Programs.Length)
            return false;
        lock (gate) inventories[device] = (inventory, DateTimeOffset.UtcNow);
        return true;
    }

    public bool Report(string device, TaskReport report)
    {
        if (report.Message is not { Length: > 0 and <= 180 }) return false;
        lock (gate)
        {
            if (!work.TryGetValue(report.Id, out var item) || item.Device != device) return false;
            if (item.UpdateMode is not null && item.Started is null) return false;
            if (item.Status is "sent" or "expired")
            {
                work[report.Id] = item with { Status = report.Success ? "done" : "failed", Detail = report.Message,
                    File = null, Finished = item.UpdateMode is not null ? DateTimeOffset.UtcNow : null };
                item.File?.Release();
            }
            return true;
        }
    }

    public IResult File(string device, Guid id, HttpResponse response)
    {
        lock (gate)
        {
            Sweep();
            if (!work.TryGetValue(id, out var item) || item.Device != device || item.Status != "sent" || item.File is not { } file)
                return Results.NotFound();
            var reader = file.OpenRead();
            file.Retain();
            response.OnCompleted(() =>
            {
                file.Release();
                return Task.CompletedTask;
            });
            return Results.File(reader, "application/octet-stream");
        }
    }

    public ActionResult[] Recent()
    {
        lock (gate)
        {
            Sweep();
            var ordered = work.Values.OrderByDescending(item => item.Created).ToArray();
            var limit = Math.Max(100, ordered.Length == 0 ? 0 : ordered.Count(item => item.Batch == ordered[0].Batch));
            return ordered.Where((item, index) => index < limit || item.UpdateMode is not null && item.Status is ("queued" or "sent"))
                .Select(item => new ActionResult(item.Task.Id, item.Device, item.Task.Kind.ToString(),
                    item.Status, item.Detail, item.Created, item.Batch)).ToArray();
        }
    }

    private void Sweep()
    {
        var now = DateTimeOffset.UtcNow;
        var interrupted = work.Values.Where(item => item.UpdateMode == LanUpdateMode.Sequential &&
            item.Status == "sent" && item.Deadline <= now).Select(item => item.Batch).ToHashSet();
        foreach (var item in work.Values.ToArray())
        {
            if (item.UpdateMode is not null && item.Status is ("queued" or "sent"))
            {
                if (item.Status == "queued" && interrupted.Contains(item.Batch))
                    work[item.Task.Id] = item with { Status = "failed", Finished = now,
                        Detail = "หยุดชุดอัปเดต เพราะยังไม่ได้รับผลจากเครื่องก่อนหน้า" };
                else if (item.Deadline <= now)
                    work[item.Task.Id] = item with { Status = "expired", Finished = now, Detail = item.Status == "queued"
                        ? "เครื่องไม่ได้รับคำสั่งอัปเดตทันเวลา" : "หมดเวลารอผลการอัปเดตจากเครื่อง" };
            }
            else if (item.Deadline <= now && item.Status is "queued" or "sent")
            {
                work[item.Task.Id] = item with { Status = "expired", Detail = "หมดเวลารอผลจากเครื่อง", File = null };
                item.File?.Release();
            }
            else if (item.File is null && (item.Finished ?? item.Created) < now.AddMinutes(-10)) work.Remove(item.Task.Id);
        }
        AdvanceUpdates(now);
    }

    public void Dispose()
    {
        lock (gate)
        {
            foreach (var item in work.Values) item.File?.Release();
            work.Clear();
        }
    }

    private void AdvanceUpdates(DateTimeOffset now)
    {
        var waiting = work.Values.Where(item => item.UpdateMode is not null && item.Status is ("queued" or "sent")).ToArray();
        if (waiting.MinBy(item => item.UpdateOrder) is not { } first) return;
        var eligible = first.UpdateMode == LanUpdateMode.Sequential ? [first] : waiting.Where(item => item.Batch == first.Batch);
        foreach (var item in eligible)
            if (item.Status == "queued" && item.Deadline == DateTimeOffset.MaxValue)
                work[item.Task.Id] = item with { Deadline = now + UpdateTimeout, Detail = "ถึงคิวแล้ว รอเครื่องรับคำสั่ง" };
    }

    public IResult ReadAudio(string credential, string device, long after)
    {
        if (!room.Desks().Any(desk => desk.Id == device && desk.Online && desk.Management)) return Results.NotFound();
        lock (gate)
        {
            if (audioExpiry > DateTimeOffset.UtcNow && listener != credential) return Results.Conflict();
            if (audioDevice != device || audioExpiry <= DateTimeOffset.UtcNow) audio.Clear();
            listener = credential;
            audioDevice = device;
            audioExpiry = DateTimeOffset.UtcNow.AddSeconds(4);
            return Results.Ok(audio.Where(frame => frame.Id > after).ToArray());
        }
    }

    public void StopAudio(string credential)
    {
        lock (gate)
        {
            if (listener != credential) return;
            audioExpiry = default;
            audio.Clear();
        }
    }

    public bool WriteAudio(string device, AudioFrame frame)
    {
        if (frame.Rate is < 8000 or > 192000 || frame.Channels is not (1 or 2) ||
            frame.Data is not { Length: > 0 and <= 380000 } || frame.Data.Length % (frame.Channels * 2) != 0) return false;
        lock (gate)
        {
            if (!Listening(device)) return false;
            audio.Enqueue(frame with { Id = ++audioSequence });
            while (audio.Count > 6) audio.Dequeue();
            return true;
        }
    }

    private bool Listening(string device) => audioDevice == device && audioExpiry > DateTimeOffset.UtcNow;

    public static bool CanWake(Device device) => VmwareFile(device) is not null || WakeOnLan.NormalizeMac(device.WakeMac) is not null;

    private async Task<(bool Sent, string Detail)> PowerOn(Device device, string? address, CancellationToken stop)
    {
        if (device.VmwareVmx is not null)
        {
            if (VmwareFile(device) is not { } vmx || !StorageFile.Exists(Vmrun))
                return (false, "ไม่พบ VMware Workstation หรือไฟล์ VM ของเครื่องนี้");
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                using (var current = RunVmware("list"))
                {
                    var output = await current.StandardOutput.ReadToEndAsync(deadline.Token);
                    await current.WaitForExitAsync(deadline.Token);
                    if (current.ExitCode == 0 && output.Split('\n').Any(line =>
                        string.Equals(line.Trim(), vmx, StringComparison.OrdinalIgnoreCase)))
                        return (true, "VM นี้ทำงานอยู่แล้ว");
                }
                using var start = RunVmware("start", vmx, "nogui");
                await start.StandardOutput.ReadToEndAsync(deadline.Token);
                await start.WaitForExitAsync(deadline.Token);
                return start.ExitCode == 0 ? (true, "VMware รับคำสั่งเปิดเครื่องแล้ว")
                    : (false, "VMware เปิด VM ไม่สำเร็จ");
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or
                OperationCanceledException or IOException)
            {
                return (false, "VMware ไม่ตอบกลับคำสั่งเปิดเครื่อง");
            }
        }

        var mac = WakeOnLan.NormalizeMac(device.WakeMac);
        if (mac is null) return (false, "ยังไม่ได้ตั้ง MAC สำหรับ Wake-on-LAN");
        return await Wake(Convert.FromHexString(mac), address, stop) ? (true, "ส่ง Wake-on-LAN แล้ว รอเครื่องออนไลน์")
            : (false, "ส่ง Wake-on-LAN ไม่สำเร็จ");
    }

    private static string Vmrun => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        "VMware", "VMware Workstation", "vmrun.exe");

    private static string? VmwareFile(Device device) => device.VmwareVmx is { } vmx &&
        Path.IsPathFullyQualified(vmx) && !vmx.StartsWith(@"\\", StringComparison.Ordinal) &&
        vmx.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase) && StorageFile.Exists(vmx) ? vmx : null;

    private static Process RunVmware(params string[] arguments)
    {
        var info = new ProcessStartInfo(Vmrun) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        info.ArgumentList.Add("-T");
        info.ArgumentList.Add("ws");
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("Cannot start VMware Workstation.");
    }

    private async Task<bool> Wake(byte[] address, string? stationAddress, CancellationToken stop)
    {
        var packet = new byte[102];
        packet.AsSpan(0, 6).Fill(255);
        for (int index = 6; index < packet.Length; index += 6) address.CopyTo(packet, index);
        try
        {
            var target = IPAddress.Broadcast;
            var local = IPAddress.Any;
            var adapters = NetworkInterface.GetAllNetworkInterfaces().Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Where(entry => entry.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(entry.Address))
                .ToArray();
            IPAddress.TryParse(stationAddress, out var station);
            IPAddress.TryParse(new Uri(school.Origin).Host, out var configured);
            var entry = adapters.Where(item => station?.AddressFamily == AddressFamily.InterNetwork &&
                    SameSubnet(item.Address, station, item.IPv4Mask))
                .OrderByDescending(item => item.PrefixLength).FirstOrDefault() ??
                adapters.FirstOrDefault(item => item.Address.Equals(configured));
            if (entry is not null)
            {
                local = entry.Address;
                var mask = entry.IPv4Mask.GetAddressBytes();
                target = new IPAddress(local.GetAddressBytes().Select((value, index) => (byte)(value | ~mask[index])).ToArray());
            }
            using var socket = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
            await socket.SendAsync(packet, new IPEndPoint(target, 9), stop);
            return true;
        }
        catch (Exception error) when (error is SocketException or NetworkInformationException) { return false; }
    }

    private static bool SameSubnet(IPAddress local, IPAddress station, IPAddress subnet)
    {
        var peer = station.GetAddressBytes();
        var mask = subnet.GetAddressBytes();
        return local.GetAddressBytes().Select((value, index) => ((value ^ peer[index]) & mask[index]) == 0)
            .All(matches => matches);
    }
}
