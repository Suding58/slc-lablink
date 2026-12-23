using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using System.Text.Json;
using Classroom.Client;
using Classroom.Server;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.SignalR;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Transforms;

if (args is ["--initialize", var folder, var origin, var desks] && int.TryParse(desks, out var count))
{
    School.Initialize(folder, origin, count);
    return;
}
if (args is ["--initialize-account", var accountFolder, var accountOrigin, var accountDesks] && int.TryParse(accountDesks, out var accountCount))
{
    School.Initialize(accountFolder, accountOrigin, accountCount, ReadTeacherSetup());
    return;
}
if (args is ["--set-installed-teacher-account", var schoolFile])
{
    School.SetInstalledTeacherAccount(schoolFile, ReadTeacherSetup());
    return;
}
if (args is ["--expand-room", var configuration])
{
    School.ExpandRoom(configuration);
    return;
}

static TeacherAccountSetup ReadTeacherSetup()
{
    Console.InputEncoding = System.Text.Encoding.UTF8;
    return JsonSerializer.Deserialize<TeacherAccountSetup>(Console.In.ReadToEnd(), Config.Json)
        ?? throw new InvalidDataException("Teacher account setup was not supplied.");
}

var school = School.Load();
var serverUri = new Uri(school.Origin);
var password = school.CertificatePasswordVariable is { } variable ? Environment.GetEnvironmentVariable(variable) : null;
using var certificate = serverUri.Scheme == "https"
    ? X509CertificateLoader.LoadPkcs12FromFile(school.Certificate ??
        throw new InvalidOperationException("A trusted server certificate is required."), password)
    : null;
var lanMode = Environment.GetEnvironmentVariable("CLASSROOM_MANAGED_LAN");
var managedLan = certificate is not null && lanMode == "1";
// Local integration runs exercise enrollment over HTTPS without advertising a room on the LAN.
var loopbackRoom = certificate is not null && serverUri.Host == "127.0.0.1" && lanMode == "loopback";
const int callbackPort = 5079;
if (serverUri.Port == callbackPort) throw new InvalidOperationException("Port 5079 is reserved for local media authentication.");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Host.UseWindowsService();
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 1_048_576;
    options.Listen(IPAddress.Loopback, callbackPort);
    if (serverUri.Scheme == "http") options.Listen(IPAddress.Loopback, serverUri.Port);
    else
    {
        if (managedLan) options.Listen(IPAddress.Any, serverUri.Port, listener => listener.UseHttps(certificate!));
        else if (IPAddress.TryParse(serverUri.Host, out var address))
            options.Listen(address, serverUri.Port, listener => listener.UseHttps(certificate!));
        else
            options.ListenAnyIP(serverUri.Port, listener => listener.UseHttps(certificate!));
    }
});
builder.Services.AddSingleton(school);
builder.Services.AddSingleton<Access>();
builder.Services.AddSingleton<StationPairings>();
builder.Services.AddSingleton<Room>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<RoomWorkflow>();
builder.Services.AddSingleton<Management>();
builder.Services.AddSingleton<ScreenNoticeStore>();
builder.Services.AddSingleton<ActivityStore>();
builder.Services.AddSingleton(new StudentSourceStore(Path.GetDirectoryName(Path.GetFullPath(School.ConfigPath))!));
builder.Services.AddSingleton(services =>
    new StudentDirectory(school.StudentIds!, school.StudentLookupEnvironmentFile,
        services.GetRequiredService<ActivityStore>(), school.StudentLookupMockFile,
        services.GetRequiredService<StudentSourceStore>()));
builder.Services.AddAuthentication("classroom").AddScheme<AuthenticationSchemeOptions, Bearer>("classroom", null);
builder.Services.AddAuthorization();
builder.Services.AddSignalR();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Shared Windows sessions have one IP but distinct, authenticated device IDs.
    options.AddPolicy("station-login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.IsInRole("device") ? Identity(context.User) : "unauthenticated", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 15, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
        }));
    options.AddPolicy("room-enrollment", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 2 * StationEnrollment.RoomCapacity, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
        }));
    options.AddPolicy("sign-in", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 15, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
        }));
    options.AddPolicy("enrollment", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 12, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
        }));
});
builder.Services.AddReverseProxy().LoadFromMemory(
    [new RouteConfig { RouteId = "webrtc", ClusterId = "media",
      Match = new RouteMatch { Path = "/media/{**remainder}", Methods = ["POST", "PATCH", "DELETE", "OPTIONS"] },
      Transforms = [new Dictionary<string, string> { ["PathRemovePrefix"] = "/media" }] }],
    [new ClusterConfig { ClusterId = "media",
      Destinations = new Dictionary<string, DestinationConfig>
      { ["local"] = new() { Address = "http://127.0.0.1:8889/" } } }])
    .AddTransforms(context => context.AddResponseTransform(transform =>
    {
        if (transform.ProxyResponse?.Headers.Location is { } location)
        {
            var path = location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString;
            if (path.StartsWith('/') && !path.StartsWith("//"))
                transform.HttpContext.Response.Headers.Location = "/media" + path;
            var request = transform.HttpContext.Request;
            const string broadcastSession = "/teacher/whep/";
            if (transform.ProxyResponse.StatusCode == HttpStatusCode.Created && HttpMethods.IsPost(request.Method) &&
                request.Path == "/media/teacher/whep" && path.StartsWith(broadcastSession, StringComparison.Ordinal) &&
                Guid.TryParseExact(path[broadcastSession.Length..], "D", out var session))
                transform.HttpContext.RequestServices.GetRequiredService<Room>().RegisterBroadcastReader(MediaBearer(request), session);
        }
        return ValueTask.CompletedTask;
    }));

var app = builder.Build();
_ = app.Services.GetRequiredService<ActivityStore>();
var pairings = app.Services.GetRequiredService<StationPairings>();
_ = app.Services.GetRequiredService<StudentDirectory>();
app.Use(async (context, next) =>
{
    var callback = context.Request.Path == "/internal/media-auth";
    if ((context.Connection.LocalPort == callbackPort) != callback)
    {
        context.Response.StatusCode = 404;
        return;
    }
    if (managedLan && !callback && (context.Connection.RemoteIpAddress is not { } remote || !LanDiscovery.IsLanAddress(remote) ||
        context.Connection.LocalIpAddress is not { } local || !LanDiscovery.IsLanAddress(local)))
    {
        context.Response.StatusCode = 403;
        return;
    }
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next();
});
app.UseStaticFiles();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ready" }));
var roomName = LanDiscovery.RoomLabel(Environment.GetEnvironmentVariable("CLASSROOM_ROOM_NAME") ?? Environment.MachineName);
if (managedLan)
{
    var pin = certificate!.GetCertHashString(HashAlgorithmName.SHA256);
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        _ = Advertise();
        _ = OfferRoom();
    });
    async Task Advertise()
    {
        try { await LanDiscovery.Respond(roomName, serverUri.Port, pin, app.Lifetime.ApplicationStopping); }
        catch (OperationCanceledException) when (app.Lifetime.ApplicationStopping.IsCancellationRequested) { }
        catch (SocketException error) { app.Logger.LogWarning(error, "LAN discovery could not bind UDP {Port}", LanDiscovery.Port); }
    }
    async Task OfferRoom()
    {
        try { await LanDiscovery.OfferRoom(serverUri, roomName, pin, app.Lifetime.ApplicationStopping); }
        catch (OperationCanceledException) when (app.Lifetime.ApplicationStopping.IsCancellationRequested) { }
    }
}
app.MapGet("/api/updates/{role}/manifest", (string role, HttpContext context) =>
    LanReleases.Serve(role, null, context));
app.MapGet("/api/updates/{role}/package/{version}", (string role, string version, HttpContext context) =>
    LanReleases.Serve(role, version, context));
app.MapPost("/internal/media-auth", (MediaAuth request, Room room) =>
    room.AuthorizeMedia(request) ? Results.NoContent() : Results.Unauthorized());
app.MapPost("/api/teacher/login", (Login login, Access access) =>
    ValidLogin(login) && access.SignIn(login) is { } token ? Results.Ok(token) : Results.Unauthorized())
    .RequireRateLimiting("sign-in");
app.MapPost("/api/teacher/recover", (TeacherAccountChange change, Access access) =>
    !TeacherCredentials.ValidNew(change.NewAccount) || !TeacherCredentials.ValidRecoveryCode(change.Proof)
        ? Results.BadRequest() : access.ChangeAccount(change, null, recovery: true) is { } code
        ? Results.Ok(code) : Results.Unauthorized()).RequireRateLimiting("sign-in");

var teacher = app.MapGroup("/api/teacher").RequireAuthorization(policy => policy.RequireRole("teacher"));
teacher.MapGet("/student-source", (StudentDirectory directory) => directory.Status());
teacher.MapPost("/student-source/api", (StudentApiSource source, StudentDirectory directory) =>
{
    try { directory.UseApi(source); return Results.Ok(directory.Status()); }
    catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
    { return Results.BadRequest(); }
});
teacher.MapPost("/student-source/roster", async (string format, HttpContext context, StudentSourceStore sources,
    StudentDirectory directory, CancellationToken stop) =>
{
    if (format is not ("csv" or "json" or "sqlite")) return Results.BadRequest();
    if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        limit.MaxRequestBodySize = StudentSourceStore.MaxBytes;
    if (context.Request.ContentLength > StudentSourceStore.MaxBytes) return Results.StatusCode(413);
    try
    {
        await sources.Import(format, context.Request.Body, stop);
        return Results.Ok(directory.Status());
    }
    catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException or
        Microsoft.VisualBasic.FileIO.MalformedLineException or Microsoft.Data.Sqlite.SqliteException or System.Text.DecoderFallbackException)
    { return Results.BadRequest(); }
});
if (certificate is not null)
{
    var enrollment = new Enrollment(school, pairings, certificate.GetCertHashString(HashAlgorithmName.SHA256),
        managedLan || loopbackRoom, roomName);
    app.MapPost("/api/enrollment", (EnrollmentStart request, HttpContext context) => enrollment.Start(request, context))
        .RequireRateLimiting("enrollment");
    app.MapPost("/api/enrollment/discover", (RoomEnrollmentStart request, HttpContext context) => enrollment.StartDiscovered(request, context))
        .RequireRateLimiting("room-enrollment");
    app.MapGet("/api/enrollment/{id:guid}", (Guid id, HttpContext context) => enrollment.Read(id, context));
    app.MapPost("/api/enrollment/{id:guid}/claim", (Guid id, HttpContext context) => enrollment.Claim(id, context));
    app.MapPost("/api/enrollment/{id:guid}/cancel", (Guid id, HttpContext context) => enrollment.CancelDiscovered(id, context));
    app.MapPost("/api/enrollment/import", (ImportStationProfile request, HttpContext context) => enrollment.Import(request, context))
        .RequireRateLimiting("enrollment");
    app.MapPost("/api/enrollment/room", (RoomSetupRequest request, HttpContext context) => enrollment.AutoPair(request, context))
        .RequireRateLimiting("enrollment");
    teacher.MapGet("/enrollment/room", enrollment.GetRoomSetupStatus);
    teacher.MapPost("/enrollment/room", enrollment.CreateRoomSetup);
    teacher.MapPost("/enrollment/room/revoke", enrollment.RevokeRoomSetup);
    teacher.MapGet("/enrollment", () => enrollment.Requests());
    teacher.MapPost("/enrollment/{id:guid}", (Guid id, EnrollmentDecision decision) => enrollment.Decide(id, decision));
    teacher.MapGet("/pairings", pairings.List);
    teacher.MapPost("/pairings/{device}/name", (string device, RenamePairedStation input) =>
    {
        var name = StationEnrollment.StationName(input.Name);
        if (!string.IsNullOrWhiteSpace(input.Name) && name is null) return Results.BadRequest();
        return pairings.Rename(device, input.PairingId, name) ? Results.NoContent() : Results.Conflict();
    });
    teacher.MapPost("/pairings/{device}/release", (string device, ReleaseStationPairing release, Room room, Management management) =>
        enrollment.Unpair(device, release, room, management));
}
teacher.MapPost("/account", (TeacherAccountChange change, Access access, HttpContext context) =>
    !TeacherCredentials.ValidNew(change.NewAccount) || change.Proof is not { Length: > 0 and <= 256 }
        ? Results.BadRequest() : access.ChangeAccount(change, context.Request.Headers.Authorization.ToString()[7..], recovery: false)
        is { } code ? Results.Ok(code) : Results.Unauthorized()).RequireRateLimiting("sign-in");
teacher.MapPost("/tools/action", async (ActionRequest request, Management tools, IHubContext<StationsHub> hub, CancellationToken stop) =>
{
    var result = tools.Send(request);
    if (result is IStatusCodeHttpResult { StatusCode: 200 } &&
        request.Kind is DeviceAction.SetVolume or DeviceAction.AdjustVolume or DeviceAction.SetMute)
        foreach (var device in request.Devices)
            if (pairings.Credential(device) is { } binding)
                await hub.Clients.Group(StationsHub.Group(device, binding)).SendAsync("stationToolsChanged", stop);
    return result;
});
teacher.MapPost("/tools/policy", async (PolicyRequest request, Management tools, IHubContext<StationsHub> hub) =>
{
    var result = tools.SetPolicy(request);
    if (result is IStatusCodeHttpResult { StatusCode: 204 })
        await hub.Clients.Groups(request.Devices.Select(device => pairings.Credential(device) is { } binding
            ? StationsHub.Group(device, binding) : null).OfType<string>().ToArray()).SendAsync("stationToolsChanged");
    return result;
});
teacher.MapPost("/tools/wake-mac/{device}", (string device, SetStationWakeMac input) =>
{
    if (input.Mac?.Length > 32) return Results.BadRequest();
    var mac = WakeOnLan.NormalizeMac(input.Mac);
    if (mac is null && !string.IsNullOrWhiteSpace(input.Mac)) return Results.BadRequest();
    return pairings.SetWakeMac(device, input.PairingId, mac) ? Results.NoContent() : Results.Conflict();
});
teacher.MapGet("/tools/policy", (Management tools) => tools.SavedPolicies());
teacher.MapGet("/tools/policy/{device}", (string device, Management tools) => tools.Policy(device));
teacher.MapPost("/tools/files", (HttpContext context, Management tools) => tools.Upload(context));
teacher.MapPost("/tools/wallpaper", (HttpContext context, Management tools) => tools.UploadWallpaper(context));
teacher.MapGet("/tools/recent", (Management tools) => tools.Recent());
teacher.MapGet("/tools/update-release", () => LanReleases.Current("student") is { } release
    ? Results.Ok(release) : Results.NotFound());
teacher.MapGet("/tools/web-status", (Management tools) => tools.WebStatuses());
teacher.MapGet("/tools/policy-status", (Management tools) => tools.PolicyStatuses());
teacher.MapPost("/tools/web-log/{device}", (string device, HttpContext context, Management tools) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return tools.RequestWebLog(device);
});
teacher.MapGet("/tools/web-log/{device}/{request:guid}", (string device, Guid request, HttpContext context, Management tools) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return tools.ReadWebLog(device, request);
});
teacher.MapGet("/tools/inventory/{device}", (string device, Management tools) => tools.Inventory(device));
teacher.MapGet("/tools/audio/{device}", (string device, long after, ClaimsPrincipal principal, Management tools) =>
    tools.ReadAudio(Credential(principal), device, after));
teacher.MapPost("/tools/audio/stop", (ClaimsPrincipal principal, Management tools) =>
{
    tools.StopAudio(Credential(principal));
    return Results.NoContent();
});
teacher.MapGet("/desks", (RoomWorkflow workflow, Management tools) =>
    workflow.Desks().Select(desk => desk with { WebExpires = tools.WebExpiry(desk.Id) }).ToArray());
teacher.MapGet("/workflow/map", (RoomWorkflow workflow) => workflow.Map());
teacher.MapPost("/workflow/map", (RoomMap map, RoomWorkflow workflow) => workflow.SaveMap(map));
teacher.MapPost("/workflow/seat-issue", (RoomSeatIssue issue, RoomWorkflow workflow) => workflow.SaveIssue(issue));
teacher.MapGet("/workflow/seats", (RoomWorkflow workflow) => workflow.Seats());
teacher.MapPost("/workflow/seats", (RoomSeat[] seats, RoomWorkflow workflow) => workflow.SaveSeats(seats));
teacher.MapGet("/workflow/help", (RoomWorkflow workflow) => workflow.Help());
teacher.MapPost("/workflow/help/{id:guid}", (Guid id, RoomWorkflow workflow) => workflow.ResolveHelp(id));
teacher.MapGet("/workflow/collections", (RoomWorkflow workflow) => workflow.Collections());
teacher.MapPost("/workflow/collections", (CollectionStart input, RoomWorkflow workflow) => workflow.OpenCollection(input));
teacher.MapPost("/workflow/collections/{id:guid}/close", (Guid id, RoomWorkflow workflow) => workflow.CloseCollection(id));
teacher.MapGet("/workflow/collections/{id:guid}/files/{file:guid}", (Guid id, Guid file, RoomWorkflow workflow) => workflow.Download(id, file));
teacher.MapGet("/workflow/power", (RoomWorkflow workflow) => workflow.PowerOrders());
teacher.MapPost("/workflow/power", (PowerOrderRequest order, RoomWorkflow workflow) => workflow.SetPower(order));
teacher.MapGet("/chat", (string? device, ActivityStore store) => store.Chat(device));
teacher.MapPost("/chat/conversations", (Dictionary<string, long> seen, ActivityStore store) =>
    seen.Count > 200 || seen.Any(item => item.Key.Length > 40 || item.Value < 0)
        ? Results.BadRequest() : Results.Ok(store.Conversations(seen)));
teacher.MapGet("/screen-notices", (ScreenNoticeStore notices) => notices.Recent());
teacher.MapPost("/screen-notices", (ScreenNoticeRequest notice, ScreenNoticeStore notices) => notices.Send(notice));
teacher.MapPost("/screen-notices/{id:guid}/cancel", (Guid id, ScreenNoticeStore notices) => notices.Cancel(id));
teacher.MapPost("/plan", (ViewPlan plan, ClaimsPrincipal principal, Room room) =>
    room.SetPlan(Credential(principal), plan) ? Results.NoContent() : Results.Conflict());
teacher.MapGet("/broadcast-fallback", (ClaimsPrincipal principal, Room room) =>
    Results.Ok(room.AcceptsFallback(School.BroadcastPath, Credential(principal))));
teacher.MapPost("/broadcast-fallback", (HttpContext context, Room room, CancellationToken stop) =>
    ReceiveFallback(context, room, School.BroadcastPath, Credential(context.User), stop));
teacher.MapPost("/broadcast-snapshot/{id:guid}", async (Guid id, HttpContext context, Room room, CancellationToken stop) =>
{
    var bytes = await ReadScreenImage(context.Request, stop);
    if (bytes is null) return Results.BadRequest();
    return room.StoreBroadcastSnapshot(Credential(context.User), id, bytes) ? Results.NoContent() : Results.Conflict();
});
teacher.MapGet("/history", (string? device, string? student, string? type, DateTimeOffset? since,
    DateTimeOffset? until, ActivityStore activity) => activity.Query(device, student, type, since, until));
teacher.MapPost("/input/{device}", async (string device, InputAction input, ClaimsPrincipal principal,
    Room room, IHubContext<StationsHub> hub, CancellationToken stop) =>
{
    if (!room.CanControl(Credential(principal), device)) return Results.Forbid();
    if (!input.Valid() || (input.Kind is "drag" or "wheel") && !room.SupportsExtendedInput(device) ||
        input.Kind == "move" && !room.SupportsSeparateCursor(device) ||
        input.Kind == "paste" && !room.SupportsClipboard(device))
        return Results.BadRequest();
    if (pairings.Credential(device) is not { } binding) return Results.Conflict();
    await hub.Clients.Group(StationsHub.Group(device, binding)).SendAsync("input", input, stop);
    return Results.NoContent();
});
teacher.MapPost("/input-files", (HttpContext context, Room room, Management tools) =>
{
    var devices = context.Request.Query["device"];
    if (devices.Count != 1 || devices[0] is not { } device ||
        !room.CanControl(Credential(context.User), device))
        return Task.FromResult(Results.Forbid());
    var credential = Credential(context.User);
    return tools.UploadFromClipboard(context, () => room.CanControl(credential, device));
});
teacher.MapPost("/notice/{device}", async (string device, Notice notice, Room room, IHubContext<StationsHub> hub, CancellationToken stop) =>
{
    if (notice.Message is not { Length: > 0 and <= 240 } || !school.Devices.Any(x => x.Id == device))
        return Results.BadRequest();
    if (pairings.Credential(device) is not { } binding) return Results.Conflict();
    room.AddChat(device, notice.Message, fromAdministrator: true);
    await hub.Clients.Group(StationsHub.Group(device, binding)).SendAsync("notice", notice, stop);
    return Results.NoContent();
});

var station = app.MapGroup("/api/station").RequireAuthorization(policy => policy.RequireRole("device"));
station.MapGet("/connection", (ClaimsPrincipal principal) => Results.Ok(new { deviceId = Identity(principal) }));
station.MapPost("/workflow/help", (ClaimsPrincipal principal, RoomWorkflow workflow) => workflow.AskHelp(Identity(principal)));
station.MapGet("/workflow/collections", (ClaimsPrincipal principal, RoomWorkflow workflow) => workflow.StationCollections(Identity(principal)));
station.MapPost("/workflow/collections/{id:guid}", (Guid id, HttpContext context, RoomWorkflow workflow) =>
    workflow.Submit(context, Identity(context.User), id));
station.MapPost("/workflow/power/{id:guid}/claim", (Guid id, HttpContext context, RoomWorkflow workflow) =>
    workflow.ClaimPower(Identity(context.User), id, context.Connection.RemoteIpAddress, context.Connection.LocalIpAddress));
station.MapGet("/workflow/power/service", (HttpContext context, RoomWorkflow workflow) =>
    workflow.PollPowerService(Identity(context.User), context.Connection.RemoteIpAddress));
station.MapPost("/workflow/power/service/{id:guid}/claim", (Guid id, HttpContext context, RoomWorkflow workflow) =>
    workflow.ClaimPower(Identity(context.User), id, context.Connection.RemoteIpAddress, context.Connection.LocalIpAddress, serviceManaged: true));
station.MapPost("/workflow/power/report", (PowerReceipt receipt, ClaimsPrincipal principal, RoomWorkflow workflow) =>
    workflow.ReportPower(Identity(principal), receipt));
station.MapPost("/fallback-image", (HttpContext context, Room room, CancellationToken stop) =>
    ReceiveFallback(context, room, Identity(context.User), null, stop));
station.MapGet("/broadcast-snapshot/{id:guid}", (Guid id, HttpContext context, Room room) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return room.ReadBroadcastSnapshot(Identity(context.User), id) is { } bytes
        ? Results.Bytes(bytes, "image/jpeg") : Results.NotFound();
});
station.MapPost("/screen-notices/report", (ScreenNoticeReceipt[] receipts, ClaimsPrincipal principal, ScreenNoticeStore notices) =>
    notices.Report(Identity(principal), Credential(principal), receipts));
station.MapGet("/tools", (ClaimsPrincipal principal, Management tools) => tools.Take(Identity(principal)));
station.MapPost("/tools/web-log", (WebLogReport report, ClaimsPrincipal principal, Management tools) =>
    tools.ReportWebLog(Identity(principal), report));
station.MapGet("/firewall/lease", (ClaimsPrincipal principal, Management tools) => tools.FirewallPolicy(Identity(principal)));
station.MapGet("/firewall/changed/{since:guid}", (Guid since, ClaimsPrincipal principal, Management tools, CancellationToken stop) =>
    tools.WaitForWebChange(Identity(principal), since, stop));
station.MapGet("/firewall", (ClaimsPrincipal principal, Management tools) =>
    tools.Policy(Identity(principal)).Effective().Web == AccessMode.BlockAll);
station.MapPost("/firewall", (FirewallReport report, ClaimsPrincipal principal, Management tools) =>
{
    if (report.Issue is { } issue && !Enum.IsDefined(issue) ||
        report.FilterRevision is not null && (!report.BrowserService || !BrowserRules.ValidRevision(report.FilterRevision)) ||
        report.BrowserIssue is { } browserIssue && !Enum.IsDefined(browserIssue) ||
        report.BrowserRevision is not null && (!report.BrowserService || !BrowserRules.ValidRevision(report.BrowserRevision)))
        return Results.BadRequest();
    tools.ReportFirewall(Identity(principal), report);
    return Results.NoContent();
});
station.MapPost("/guest-access", (Login login, Access access) =>
    ValidLogin(login) && access.Verify(login) ? Results.NoContent() : Results.Unauthorized())
    .RequireRateLimiting("sign-in");
station.MapPost("/tools/inventory", (StationInventory inventory, ClaimsPrincipal principal, Management tools) =>
    tools.SetInventory(Identity(principal), inventory) ? Results.NoContent() : Results.BadRequest());
station.MapPost("/tools/report", (TaskReport report, ClaimsPrincipal principal, Management tools) =>
    tools.Report(Identity(principal), report) ? Results.NoContent() : Results.BadRequest());
station.MapGet("/tools/files/{id:guid}", (Guid id, HttpContext context, Management tools) =>
    tools.File(Identity(context.User), id, context.Response));
station.MapPost("/tools/audio", (AudioFrame frame, ClaimsPrincipal principal, Management tools) =>
    tools.WriteAudio(Identity(principal), frame) ? Results.NoContent() : Results.Conflict());
station.MapPost("/pulse", (StudentPulse pulse, HttpContext context, Room room, ScreenNoticeStore notices, RoomWorkflow workflow) =>
{
    if (pulse.SessionId is { Length: > 40 } || pulse.VideoError is { Length: > 180 } ||
        pulse.WebRevision is not null && !BrowserRules.ValidRevision(pulse.WebRevision) ||
        pulse.WebIssue is { } issue && !Enum.IsDefined(issue) ||
        pulse.AppPolicyRevision is not null && !BrowserRules.ValidRevision(pulse.AppPolicyRevision) ||
        (pulse.AppliedLocks & ~StationLocks.All) != 0 || !Enum.IsDefined(pulse.Entry) ||
        pulse.OutputVolume is < 0 or > 100 || pulse.Version is { } build && !build.IsValid() || !Enum.IsDefined(pulse.PowerBlock) ||
        pulse.WindowsSessionInstance == Guid.Empty ||
        pulse.DetectedWakeMac is { } mac && WakeOnLan.NormalizeMac(mac) is null) return Results.BadRequest();
    var id = Identity(context.User);
    var state = room.Pulse(id, pulse, context.Connection.RemoteIpAddress);
    return Results.Ok(state with { Notice = pulse.ScreenNotices ? notices.Next(id, Credential(context.User)) : null, RoomName = roomName, Power = pulse.Workflow ? workflow.Pending(id) : null });
});
station.MapPost("/login", async (StudentLogin login, ClaimsPrincipal principal,
    StudentDirectory directory, Room room, CancellationToken stop) =>
{
    var studentId = login.StudentId?.Trim();
    if (!StudentLogin.IsValidId(studentId)) return Results.BadRequest();
    DirectoryStudent? student;
    try { student = await directory.Find(studentId!, stop); }
    catch (StudentDirectoryUnavailableException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    if (student is null) return Results.NotFound();
    var session = room.SignIn(Identity(principal), Credential(principal), student, stop, out var activeStation);
    if (activeStation is not null) return Results.Conflict(new StudentLoginConflict(activeStation));
    return session is null ? Results.Conflict() : Results.Ok(session);
}).RequireRateLimiting("station-login");
station.MapPost("/logout", (StudentLogout logout, ClaimsPrincipal principal, Room room) =>
{
    if (!Guid.TryParseExact(logout.SessionId, "N", out _)) return Results.BadRequest();
    room.SignOut(Identity(principal), logout.SessionId);
    return Results.NoContent();
});
station.MapPost("/log", (Activity[] entries, ClaimsPrincipal principal, ActivityStore store) =>
    store.Append(Identity(principal), entries) ? Results.NoContent() : Results.BadRequest());
station.MapPost("/log-batch", (Activity[] entries, ClaimsPrincipal principal, ActivityStore store) =>
    entries.Length is >= 1 and <= 100 ? Results.Ok(store.Import(Identity(principal), entries)) : Results.BadRequest());
station.MapPost("/chat", (Notice message, ClaimsPrincipal principal, Room room) =>
{
    if (message.Message is not { Length: > 0 and <= 240 } || string.IsNullOrWhiteSpace(message.Message))
        return Results.BadRequest();
    room.AddChat(Identity(principal), message.Message.Trim());
    return Results.NoContent();
});

app.MapPost("/api/media/ticket", (MediaRequest request, ClaimsPrincipal principal, Room room) =>
{
    var role = principal.IsInRole("teacher") ? "teacher" : "device";
    var subject = role == "teacher" ? Credential(principal) : Identity(principal);
    return room.Issue(role, subject, request) is { } ticket ? Results.Ok(ticket) : Results.Forbid();
}).RequireAuthorization();
app.MapGet("/api/media/fallback/{path}", async (string path, HttpContext context, Room room) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return await room.RequestFallback(path, MediaBearer(context.Request), context);
});
app.MapGet("/api/media/cursor/{path}", (string path, HttpContext context, Room room) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var token = System.Net.Http.Headers.AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header) &&
        header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? header.Parameter : null;
    return room.ReadCursor(path, token);
});
app.MapHub<StationsHub>("/station-hub");
app.MapReverseProxy(proxy => proxy.Use(async (context, next) =>
{
    var components = context.Request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (components is null || components.Length is not (3 or 4) ||
        components[2] is not ("whip" or "whep") ||
        (components[1] != School.BroadcastPath && !school.Devices.Any(x => School.DevicePath(x.Id) == components[1])))
    {
        context.Response.StatusCode = 404;
        return;
    }
    await next();
}));
await app.RunAsync();

static string Identity(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier)!;
static string Credential(ClaimsPrincipal user) => user.FindFirstValue("credential")!;
static string? MediaBearer(HttpRequest request) =>
    System.Net.Http.Headers.AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header) &&
    header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? header.Parameter : null;
static async Task<IResult> ReceiveFallback(HttpContext context, Room room, string device, string? teacher, CancellationToken stop)
{
    if (!room.AcceptsFallback(device, teacher)) return Results.NoContent();
    var bytes = await ReadScreenImage(context.Request, stop);
    if (bytes is null) return Results.BadRequest();
    room.AcceptFallback(device, bytes, teacher);
    return Results.NoContent();
}

static async Task<byte[]?> ReadScreenImage(HttpRequest request, CancellationToken stop)
{
    if (request.ContentLength is not (>= 4 and <= Room.FallbackImageLimit) || request.ContentType != "image/jpeg") return null;
    var bytes = new byte[(int)request.ContentLength.Value];
    try { await request.Body.ReadExactlyAsync(bytes, stop); }
    catch (EndOfStreamException) { return null; }
    return bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[^2] == 0xff && bytes[^1] == 0xd9 ? bytes : null;
}
static bool ValidLogin(Login login) => login.User is { Length: > 0 and <= 80 } &&
    login.Password is { Length: > 0 and <= 256 };
