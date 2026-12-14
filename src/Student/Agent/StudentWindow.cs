using Process = System.Diagnostics.Process;
using ProcessStartInfo = System.Diagnostics.ProcessStartInfo;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Classroom.Client;
using Classroom.Desktop;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Classroom.Student;

internal sealed class StudentWindow : Form
{
    private static readonly TimeSpan ConnectionGrace = TimeSpan.FromSeconds(8);
    private const int PreviewFallbackInterval = 400;
    private const int FocusFallbackInterval = 80;
    private const int FallbackImageLimit = 256 * 1024;
    private static readonly System.Drawing.Imaging.ImageCodecInfo JpegEncoder = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
        .First(codec => codec.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
    private AgentConfig config;
    private readonly ClassroomApi api;
    private readonly string? detectedWakeMac;
    private readonly Guid windowsSessionInstance = Guid.NewGuid();
    private bool windowsSessionAvailable;
    private PowerBlockReason powerBlock;
    private long nextPowerHostCheck;
    private readonly PowerCountdown powerCountdown = new();
    private readonly ScreenPublisher publisher;
    private readonly Outbox outbox;
    private readonly string videoCache;
    private readonly HubConnection hub;
    private readonly CancellationTokenSource lifetime = new();
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1100 };
    private readonly System.Windows.Forms.Timer webTimer = new() { Interval = 200 };
    private readonly System.Windows.Forms.Timer fallbackTimer = new() { Interval = PreviewFallbackInterval };
    private readonly System.Windows.Forms.Timer cursorTimer = new() { Interval = 33 };
    private ScreenCursor? lastCursor;
    private long lastCursorAt;
    private bool sendingCursor;
    private readonly StudentHomeWindow home;
    private readonly bool probingStartup;
    private string connection = "กำลังเชื่อมต่อ LAN";
    private StatusTone connectionTone = StatusTone.Attention;
    private bool pendingLogs;
    private int? responseMilliseconds;
    private string? reportedRoom;
    private string? administratorStationName;
    private bool entryVisible;
    private bool monitoringActive;
    private readonly NotifyIcon tray;
    private readonly ClassroomLocks classroomLocks = new();
    private readonly WebRestrictionNotice webNotice;
    private BlockNoticeSite? blockSite;
    private long siteRetryAt;
    private readonly ScreenNoticeDisplay screenNotices;
    private readonly StationTools tools;
    private bool guest;
    private bool Waiting => session is null && !guest;
    private int entryRevision;
    private Form? restrictedApp;
    private readonly TrayStatusItem trayMonitoring = new("สถานะการส่งภาพ: ไม่ได้ส่งภาพหน้าจอ") { AccessibleRole = AccessibleRole.StaticText };
    private readonly TrayStatusItem trayAudio = new("กำลังส่งเสียงจากเครื่องให้ผู้ดูแล")
        { Available = false, AccessibleRole = AccessibleRole.StaticText };
    private readonly Bitmap trayIdleGlyph;
    private readonly Bitmap traySharingGlyph;
    private readonly Bitmap trayControlGlyph;
    private ForegroundEvents? foreground;
    private StudentSession? session;
    private BroadcastWindow? broadcast;
    private DateTimeOffset nextCapture;
    private DateTimeOffset nextUpload;
    private DateTimeOffset lastServerPulse;
    private StationState? wantedMedia;
    private string? lastApp;
    private string? lastDomain;
    private readonly BrowserDomains browserDomains = new();
    private (nint Window, BrowserAddress Address)? observedWebsite;
    private bool readingDomain;
    private bool control;
    private bool occupied;
    private bool mediaBusy;
    private bool capturingFallback;
    private DateTimeOffset lastFallbackSent;
    private bool flushing;
    private bool legacyHistory;
    private CancellationTokenSource? loginAttempt;
    private bool ending;
    private bool desktopLocked;
    public AgentConfig? NextConfiguration { get; private set; }
    internal (StudentSession? Session, bool Guest, bool DesktopLocked)? NextIdentity { get; private set; }
    private bool discoveringRoom;
    private long nextRoomSearch;

    private sealed class TrayStatusItem(string text) : ToolStripMenuItem(text)
    {
        public override bool CanSelect => false;
    }

    public StudentWindow(AgentConfig config, StudentHomeWindow home, bool probingStartup = false)
    {
        this.config = config;
        this.home = home;
        this.probingStartup = probingStartup;
        ShowInTaskbar = false;
        api = new ClassroomApi(config.Origin, config.CertificateSha256) { Token = $"{config.DeviceId}.{config.DeviceKey}" };
        detectedWakeMac = WakeOnLan.DetectEthernetMac(api.Origin);
        screenNotices = new ScreenNoticeDisplay(api);
        publisher = new ScreenPublisher(config.Ffmpeg, config.CertificateSha256, config.GdiCapture);
        var storage = config.Data ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ClassroomMvp", config.DeviceId!);
        outbox = new Outbox(storage);
        webNotice = new WebRestrictionNotice(Path.Combine(storage, "web-notice"));
        tools = new StationTools(api, storage, NotifyFromTeacher, PolicyChanged, SetAudioNotice, GrantGuest, SignOutFromTeacher,
            windowsSessionInstance,
            () => !desktopLocked && !Waiting && !classroomLocks.Applied.HasFlag(StationLocks.Screen) &&
                wantedMedia is not { Broadcast: true, BroadcastFullScreen: true });
        videoCache = Path.Combine(storage, "webview");
        hub = new HubConnectionBuilder()
            .WithUrl(new Uri(api.Origin, "station-hub"), options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(api.Token);
                if (config.CertificateSha256 is { } pin)
                {
                    options.HttpMessageHandlerFactory = handler =>
                    {
                        if (handler is HttpClientHandler http)
                        {
                            http.AllowAutoRedirect = false;
                            http.ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
                                request.RequestUri is { } uri && uri.GetLeftPart(UriPartial.Authority) ==
                                    api.Origin.GetLeftPart(UriPartial.Authority) && TlsPin.MatchesOrigin(pin, certificate, errors, api.Origin);
                        }
                        return handler;
                    };
                    options.WebSocketConfiguration = socket => socket.RemoteCertificateValidationCallback =
                        (_, certificate, _, errors) => TlsPin.MatchesOrigin(pin, certificate, errors, api.Origin);
                }
            })
            .WithAutomaticReconnect()
            .Build();
        hub.On<InputAction>("input", input => OnUi(() =>
        {
            if (control && !desktopLocked && InteractiveDesktop.IsAvailable() && classroomLocks.Applied == StationLocks.None &&
                (publisher.Video || wantedMedia?.FallbackCapture == true &&
                    DateTimeOffset.UtcNow - lastFallbackSent < TimeSpan.FromSeconds(3)) &&
                monitoringActive && tray?.Visible == true &&
                DateTimeOffset.UtcNow - lastServerPulse < TimeSpan.FromSeconds(4))
                DesktopInput.Apply(input);
        }));

        var menu = new ContextMenuStrip { ShowImageMargin = true, ImageScalingSize = new Size(20, 20) };
        Bitmap MenuGlyph(string icon)
        {
            var image = StudentBrand.MenuGlyph(icon);
            menu.Disposed += (_, _) => image.Dispose();
            return image;
        }
        trayIdleGlyph = MenuGlyph("monitor-off");
        traySharingGlyph = MenuGlyph("screen-share");
        trayControlGlyph = MenuGlyph("cursor");
        trayMonitoring.Image = trayIdleGlyph;
        trayAudio.Image = MenuGlyph("volume-loud");
        menu.Items.Add(trayMonitoring);
        menu.Items.Add(trayAudio);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("เปิดหน้าต่างผู้ใช้", MenuGlyph("widget-2"), (_, _) => home.ShowHome());
        menu.Items.Add("ตั้งค่าเครื่อง (Ctrl+Alt+F11)", MenuGlyph("settings-minimalistic"), (_, _) => home.ShowSettings());
        menu.Items.Add("เปิดโฟลเดอร์ไฟล์จากผู้ดูแล", MenuGlyph("folder-with-files"), (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(tools.Inbox);
                using var explorer = Process.Start(new ProcessStartInfo(tools.Inbox) { UseShellExecute = true });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                NotifyFromTeacher("เปิดโฟลเดอร์ไฟล์จากผู้ดูแลไม่ได้");
            }
        });
        tray = new NotifyIcon
        {
            Icon = StudentBrand.TrayIcon(sharing: false), Visible = !probingStartup, ContextMenuStrip = menu,
            Text = $"{ProductIdentity.Name} · ไม่ได้ส่งภาพหน้าจอ"
        };
        tray.DoubleClick += (_, _) => home.ShowHome();
        hub.On<Notice>("notice", notice => OnUi(() =>
        {
            AppendChat("ผู้ดูแล · " + notice.Message);
            tray.ShowBalloonTip(4000, "ข้อความจากผู้ดูแล", notice.Message, ToolTipIcon.Info);
        }));
        hub.On("stationToolsChanged", () => OnUi(() =>
        {
            if (!ending) _ = tools.Refresh(desktopLocked, lifetime.Token, expedited: true);
        }));
        webTimer.Tick += (_, _) =>
        {
            var name = ForegroundEvents.Current();
            ReviewWebPolicy(name);
            if (tools.Access.Web != AccessMode.Open && BrowserDomains.BlockAllTarget(name))
                _ = SampleActivity();
        };
        timer.Tick += (_, _) =>
        {
            classroomLocks.Expire();
            powerCountdown.Tick();
            tools.ExpireWebLease();
            if (DateTimeOffset.UtcNow - lastServerPulse > ConnectionGrace) StopMedia();
            ReviewEntry(takeFocus: true);
            _ = SampleActivity();
            _ = Pulse();
        };
        fallbackTimer.Tick += (_, _) => _ = SendFallbackFrame();
        cursorTimer.Tick += (_, _) => _ = SendCursor();
    }

    public void StartAgent()
    {
        _ = Handle;
        home.Connect(this);
        pendingLogs = outbox.HasPending();
        UpdateStatus();
        if (probingStartup) return;
        if (!StudentApp.RuntimeLogged)
        {
            StudentApp.RuntimeLogged = true;
            if (StudentApp.PreviousRunInterrupted) Record("runtime", "previous_run_interrupted");
            Record("runtime", "agent_started");
        }
        foreground = new ForegroundEvents(name =>
        {
            observedWebsite = null;
            if (Waiting) ReviewEntry(takeFocus: true);
            else
            {
                ReviewPolicies(name);
                if (tools.Access.Web != AccessMode.Open && BrowserDomains.BlockAllTarget(name))
                    _ = SampleActivity();
            }
            if (Waiting || desktopLocked || string.Equals(name, lastApp, StringComparison.OrdinalIgnoreCase)) return;
            lastApp = name;
            Record("app", name);
        });
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        ReviewEntry(takeFocus: true);
        timer.Start();
        _ = Pulse();
    }

    public void StopAgent()
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (!InvokeRequired) { ending = true; Close(); }
        else OnUi(() => { ending = true; Close(); });
    }

    public Task<bool> RequestMessage(string value) => FromHome(() => SendMessage(value), false);
    internal Task<bool> RequestHelp() => FromHome(async () =>
    {
        try
        {
            await api.Post("api/station/workflow/help", new { }, lifetime.Token);
            return true;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { return false; }
    }, false);
    internal Task<StationCollection[]> ActiveCollections() => FromHome(() =>
        api.Get<StationCollection[]>("api/station/workflow/collections", lifetime.Token), Array.Empty<StationCollection>());
    internal Task<CollectionFile?> SubmitCollection(Guid id, string name, Stream attachment) => FromHome(async () =>
    {
        using var upload = new ClassroomApi(api.Origin.AbsoluteUri, config.CertificateSha256, TimeSpan.FromMinutes(2))
            { Token = api.Token };
        return (CollectionFile?)await upload.Upload<CollectionFile>(
            $"api/station/workflow/collections/{id:D}?name={Uri.EscapeDataString(name)}", attachment, lifetime.Token);
    }, null);
    public Task<string?> RequestLogin(string id) => FromHome(() => Login(id), null);
    public Task<bool> RequestGuest() => FromHome(() => Task.FromResult(ContinueAsGuest()), false);
    public void RequestSignOut() => OnUi(Logout);
    internal Task<bool> CanOpenSettings() => FromHome(() => Task.FromResult(!desktopLocked && classroomLocks.Applied == StationLocks.None), false);
    internal Task<string?> RequestSettings(AgentConfig requested) => FromHome(() =>
    {
        if (NextConfiguration is not null || desktopLocked || classroomLocks.Applied != StationLocks.None)
            return Task.FromResult<string?>("เครื่องยังไม่พร้อมเปลี่ยนการตั้งค่า");
        if (requested.PendingPairing is not null)
        {
            if (ChangeConnection(requested) is { } error) return Task.FromResult<string?>(error);
            if (session is not null) Record("logout", null);
        }
        else
        {
            var updated = config with { StationName = requested.StationName, RoomName = reportedRoom ?? requested.RoomName };
            if (updated != config)
            {
                if (StudentConfiguration.Save(StudentApp.ConfigurationPath, updated, config) is { } error)
                    return Task.FromResult<string?>(error);
                config = updated;
                home.UpdatePreferences(updated);
            }
        }
        return Task.FromResult<string?>(null);
    }, "โปรแกรมกำลังสลับการเชื่อมต่อ");

    private async Task<T> FromHome<T>(Func<Task<T>> action, T unavailable)
    {
        if (IsDisposed || !IsHandleCreated || ending) return unavailable;
        try
        {
            return await InvokeAsync<T>(async _ => ending ? unavailable : await action(), lifetime.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException &&
            (ending || IsDisposed || !IsHandleCreated || lifetime.IsCancellationRequested))
        {
            return unavailable;
        }
    }

    private string? ChangeConnection(AgentConfig updated)
    {
        if (NextConfiguration is not null || ending) return "กำลังสลับการเชื่อมต่อ";
        if (StudentConfiguration.Save(StudentApp.ConfigurationPath, updated, config) is { } error) return error;
        if (updated.PendingPairing is null) NextIdentity = (session, guest, desktopLocked);
        NextConfiguration = updated;
        BeginInvoke(() =>
        {
            StopAgent();
            System.Windows.Forms.Application.ExitThread();
        });
        return null;
    }

    internal void RestoreIdentity((StudentSession? Session, bool Guest, bool DesktopLocked) identity) =>
        (session, guest, desktopLocked) = identity;

    private async Task RediscoverRoom()
    {
        if (discoveringRoom || NextConfiguration is not null ||
            Environment.TickCount64 < nextRoomSearch || config.CertificateSha256 is null) return;
        nextRoomSearch = Environment.TickCount64 + Random.Shared.Next(4500, 7001);
        discoveringRoom = true;
        var lastPulse = lastServerPulse;
        try
        {
            var address = await LanDiscovery.FindPaired(config, lifetime.Token, receiveRoomOffers: true);
            if (address is not null && !ending && lastPulse == lastServerPulse)
            {
                var error = ChangeConnection(config with { Origin = address.AbsoluteUri });
                if (error is not null) home.Report(error);
            }
        }
        catch (Exception error) when (error is System.Net.Sockets.SocketException or OperationCanceledException) { }
        finally { discoveringRoom = false; }
    }

    private void UpdateStatus() => home.UpdateStatus(connection, connectionTone,
        Waiting ? EntryState.Waiting : guest ? EntryState.Guest : EntryState.Student, session?.User, pendingLogs,
        responseMilliseconds, reportedRoom, administratorStationName);

    private async Task<string?> Login(string id)
    {
        if (loginAttempt is not null || !Waiting) return null;
        if (!StudentLogin.IsValidId(id)) return "กรอกเลขประจำตัวเป็นตัวเลข";
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        loginAttempt = attempt;
        try
        {
            using var loginApi = new ClassroomApi(config.Origin, config.CertificateSha256, TimeSpan.FromSeconds(12))
                { Token = api.Token };
            var found = await loginApi.Post<StudentSession>("api/station/login", new StudentLogin(id), attempt.Token);
            if (attempt.IsCancellationRequested || ending || !Waiting) return null;
            session = found;
            lastApp = null;
            lastDomain = null;
            UpdateStatus();
            ReleaseEntry();
            return null;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            if (attempt.IsCancellationRequested) return null;
            return error switch
            {
                HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } => "ไม่พบเลขประจำตัวนี้ในทะเบียนโรงเรียน",
                HttpRequestException { StatusCode: System.Net.HttpStatusCode.ServiceUnavailable } =>
                    "ทะเบียนโรงเรียนติดต่อไม่ได้ และไม่มีผลยืนยันเลขนี้ในเครื่องผู้ดูแล",
                _ => "ติดต่อเครื่องผู้ดูแลไม่ได้ กรุณาลองอีกครั้ง"
            };
        }
        finally
        {
            if (ReferenceEquals(loginAttempt, attempt)) loginAttempt = null;
        }
    }

    private bool ContinueAsGuest()
    {
        if (ending || desktopLocked || !Waiting) return false;
        guest = true;
        lastApp = null;
        lastDomain = null;
        var attempt = loginAttempt;
        loginAttempt = null;
        UpdateStatus();
        ReleaseEntry();
        attempt?.Cancel();
        Record("guest_login", null);
        return true;
    }

    private string GrantGuest()
    {
        if (ending || desktopLocked) throw new InvalidOperationException("เครื่องผู้ใช้ยังไม่พร้อม");
        if (!Waiting) return "เครื่องนี้เข้าใช้งานอยู่แล้ว";
        if (loginAttempt is not null) throw new InvalidOperationException("เครื่องกำลังตรวจเลขประจำตัว");
        ContinueAsGuest();
        return "อนุญาตให้เข้าใช้งานโดยไม่ระบุเลขประจำตัวแล้ว";
    }

    private void Logout()
    {
        if (Waiting) return;
        Record("logout", null);
        entryRevision++;
        session = null;
        guest = false;
        lastApp = null;
        lastDomain = null;
        UpdateStatus();
        home.ClearMessages();
        CloseBroadcast();
        ReviewEntry(takeFocus: true);
    }

    private string SignOutFromTeacher()
    {
        if (ending) throw new InvalidOperationException("เครื่องผู้ใช้ยังไม่พร้อม");
        if (Waiting)
        {
            var attempt = loginAttempt;
            loginAttempt = null;
            attempt?.Cancel();
            ReviewEntry(takeFocus: true);
            return "เครื่องนี้อยู่ที่หน้าใส่เลขประจำตัวแล้ว";
        }
        Logout();
        return $"ออกจากระบบ {ProductIdentity.Name} แล้ว";
    }

    private void ReviewEntry(bool takeFocus = false)
    {
        if (!Waiting || ending || desktopLocked) return;
        if (broadcast is { Visible: true, IsDisposed: false } && wantedMedia?.Broadcast == true) return;
        if (classroomLocks.Applied.HasFlag(StationLocks.Screen))
        {
            ReleaseEntry();
            return;
        }
        entryVisible = true;
        home.BringEntry(takeFocus);
    }

    private void ReleaseEntry()
    {
        if (!entryVisible) return;
        entryVisible = false;
        home.ReleaseEntry();
    }

    private async Task<bool> SendMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || Waiting) return false;
        int revision = entryRevision;
        try
        {
            await api.Post("api/station/chat", new Notice(text.Trim()), lifetime.Token);
            if (ending || entryRevision != revision) return false;
            AppendChat("ฉัน · " + text.Trim());
            return true;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            if (!ending && entryRevision == revision) AppendChat("ส่งข้อความไม่สำเร็จ");
            return false;
        }
    }

    private void AppendChat(string text) => home.AddMessage(text);

    private async Task Pulse()
    {
        if (occupied || ending) return;
        occupied = true;
        try
        {
            if (Environment.TickCount64 >= nextPowerHostCheck)
            {
                powerBlock = WindowsPower.HostBlock(api.Origin);
                windowsSessionAvailable = WindowsStudentSession.IsAvailable();
                nextPowerHostCheck = Environment.TickCount64 + 5000;
            }
            var desktopAvailable = !desktopLocked && InteractiveDesktop.IsAvailable();
            if (!desktopAvailable && publisher.Mode != "off") publisher.Stop();
            var started = Stopwatch.GetTimestamp();
            var state = await api.Post<StationState>("api/station/pulse",
                new StudentPulse(session?.Id, publisher.Video, publisher.Error, ExtendedViewer: true, PresentationModes: true,
                    LockControls: true, AppliedLocks: classroomLocks.Applied, Management: true, WebManagement: tools.NativeWebPrepared,
                    WebRevision: tools.WebRevision, WebRuleFailed: tools.NativeWebFailed, NativeWebPolicy: tools.NativeWebPrepared,
                    Entry: Waiting ? EntryState.Waiting : guest ? EntryState.Guest : EntryState.Student,
                    WallpaperTools: true, SignOutTools: true, ScreenNotices: true, StationName: config.StationName,
                    AppPolicyReporting: true, AppPolicyRevision: tools.AppPolicyRevision,
                    CursorSeparated: wantedMedia?.SeparateCursor == true &&
                        (publisher.Video ? publisher.CursorSeparated : wantedMedia.FallbackCapture),
                    OutputVolume: wantedMedia?.Capture is "focus" or "focus-native" ? StationTools.OutputVolume() : null, Workflow: true,
                    CloseOpenAppsTools: true, Version: new StationVersion(
                        ProductIdentity.DisplayVersion(typeof(StudentWindow).Assembly),
                        typeof(StudentWindow).Assembly.GetName().Version!.ToString(3),
                        StationTools.CanUpdate && api.Origin.Scheme == "https" &&
                            config.CertificateSha256 is { } pin && TlsPin.Valid(pin),
                        File.Exists(Path.Combine(StationPackage.Root, StationPackage.Key)) &&
                        File.Exists(Path.Combine(StationPackage.Root, StationPackage.ServiceExe))), DetectedWakeMac: detectedWakeMac,
                    DesktopUnavailable: !desktopAvailable, DesktopActions: true, PowerBlock: powerBlock,
                    WindowsSessionInstance: desktopAvailable && windowsSessionAvailable ? windowsSessionInstance : null,
                    ClipboardTools: true, LargeFileTransfers: true, ExtendedFileTransfers: true, WebIssue: tools.NativeWebIssue),
                lifetime.Token);
            if (ending) return;
            responseMilliseconds = (int)Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            reportedRoom = LanDiscovery.PairingRoomName(state.RoomName) ?? reportedRoom;
            administratorStationName = state.AdministratorStationName;
            lastServerPulse = DateTimeOffset.UtcNow;
            control = state.Control && desktopAvailable;
            connection = "เชื่อมต่อเครื่องผู้ดูแล";
            connectionTone = StatusTone.Ready;
            UpdateStatus();
            wantedMedia = state;
            if (desktopAvailable && state.FallbackCapture && state.Capture != "off")
            {
                fallbackTimer.Interval = state.Capture == "preview" ? PreviewFallbackInterval : FocusFallbackInterval;
                if (!fallbackTimer.Enabled)
                {
                    fallbackTimer.Start();
                    _ = SendFallbackFrame();
                }
            }
            else fallbackTimer.Stop();
            var presenting = state.Broadcast && !desktopLocked;
            classroomLocks.Set(desktopLocked ? StationLocks.None : state.Locks, state.LockSeconds, state.RestoreLocks,
                presenting);
            if (!desktopLocked) _ = powerCountdown.Update(state.Power, api, lifetime.Token);
            cursorTimer.Enabled = state.SeparateCursor && !desktopLocked && !state.Locks.HasFlag(StationLocks.Screen);
            UpdateBroadcastPresentation(presenting, state.BroadcastFullScreen || Waiting ||
                classroomLocks.Applied.HasFlag(StationLocks.Screen), state.BroadcastSnapshot);
            ReviewPolicies();
            ReviewEntry();
            classroomLocks.RaiseBanners();
            screenNotices.Update(state.Notice, !Waiting && !desktopLocked && classroomLocks.Applied == StationLocks.None &&
                (!state.Broadcast || !state.BroadcastFullScreen) && restrictedApp is null);
            _ = screenNotices.Flush(lifetime.Token);
            _ = tools.Refresh(desktopLocked, lifetime.Token);
            if (!mediaBusy) _ = RefreshMedia(state);
            if (hub.State == HubConnectionState.Disconnected) _ = StartHub();
            if (DateTimeOffset.UtcNow >= nextUpload && !flushing) _ = UploadLogs();
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            if (!ending)
            {
                var rejected = error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized };
                var offline = DateTimeOffset.UtcNow - lastServerPulse > ConnectionGrace;
                if (offline || rejected) StopMedia(clearPolicies: rejected);
                connection = rejected ? "เครื่องยังไม่ได้จับคู่" : offline ? "กำลังรอเครื่องผู้ดูแล" : "กำลังเชื่อมต่อใหม่";
                connectionTone = offline || rejected ? StatusTone.Error : StatusTone.Attention;
                responseMilliseconds = null;
                UpdateStatus();
                if (offline && !rejected && (error is HttpRequestException { StatusCode: null } or OperationCanceledException))
                    _ = RediscoverRoom();
            }
        }
        catch (Exception error)
        {
            if (!ending) home.Report(error.Message);
        }
        finally { occupied = false; }
    }

    private async Task RefreshMedia(StationState state)
    {
        mediaBusy = true;
        try { await ApplyMedia(state); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidDataException)
        {

        }
        catch (Exception)
        {

        }
        finally { mediaBusy = false; }
    }

    private async Task SendFallbackFrame()
    {
        if (ending || desktopLocked || !InteractiveDesktop.IsAvailable() ||
            wantedMedia is not { FallbackCapture: true, Capture: not "off" } state ||
            DateTimeOffset.UtcNow - lastServerPulse > TimeSpan.FromSeconds(4))
        {
            fallbackTimer.Stop();
            return;
        }
        if (capturingFallback) return;
        capturingFallback = true;
        try
        {
            var width = state.Capture == "preview" ? 640 : 1280;
            var frame = await Task.Run(() => CaptureFallbackFrame(width), lifetime.Token);
            if (!ending && !desktopLocked && InteractiveDesktop.IsAvailable() && wantedMedia is { FallbackCapture: true } current &&
                current.Capture == state.Capture && frame is not null)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(450));
                await api.PostImage("api/station/fallback-image", frame, timeout.Token);
                lastFallbackSent = DateTimeOffset.UtcNow;
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or ExternalException or System.ComponentModel.Win32Exception)
        {
            if (error is not (HttpRequestException or OperationCanceledException))
            {
                Program.Journal.Write("fallback_capture_failed", error: error);
                fallbackTimer.Stop();
            }
        }
        finally { capturingFallback = false; }
    }

    private async Task SendCursor()
    {
        if (ending || sendingCursor || hub.State != HubConnectionState.Connected ||
            wantedMedia?.SeparateCursor != true || desktopLocked || !monitoringActive || !tray.Visible ||
            DateTimeOffset.UtcNow - lastServerPulse > TimeSpan.FromSeconds(4)) return;
        var cursor = DesktopInput.ReadCursor();
        if (cursor == lastCursor && Stopwatch.GetElapsedTime(lastCursorAt) < TimeSpan.FromMilliseconds(500)) return;
        sendingCursor = true;
        lastCursor = cursor;
        lastCursorAt = Stopwatch.GetTimestamp();
        try { await hub.SendAsync("PublishCursor", cursor, lifetime.Token); }
        catch (Exception failure) when (failure is InvalidOperationException or OperationCanceledException or IOException) { }
        finally { sendingCursor = false; }
    }

    private static byte[]? CaptureFallbackFrame(int width)
    {
        if (Screen.PrimaryScreen is not { } screen) return null;
        var bounds = screen.Bounds;
        using var screenImage = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(screenImage))
            graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
        var scale = Math.Min(1d, Math.Min((double)width / bounds.Width, 1080d / bounds.Height));
        width = Math.Max(1, (int)(bounds.Width * scale));
        var height = Math.Max(1, (int)(bounds.Height * scale));
        using var frame = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(frame))
        {
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            graphics.DrawImage(screenImage, 0, 0, width, height);
        }
        using var buffer = new MemoryStream();
        using var parameters = new System.Drawing.Imaging.EncoderParameters(1);
        foreach (var quality in new[] { 80L, 54L, 32L, 18L })
        {
            using var parameter = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            parameters.Param[0] = parameter;
            buffer.SetLength(0);
            frame.Save(buffer, JpegEncoder, parameters);
            if (buffer.Length <= FallbackImageLimit) return buffer.ToArray();
        }
        return null;
    }

    private async Task ApplyMedia(StationState state)
    {
        if (desktopLocked || !InteractiveDesktop.IsAvailable() || state.Capture == "off")
        {
            if (publisher.Mode != "off") publisher.Stop();
            UpdateMonitoringNotice(null);
            nextCapture = DateTimeOffset.MinValue;
        }
        else
        {
            if (publisher.Mode != "off" && (publisher.Mode != state.Capture || publisher.CursorSeparated != state.SeparateCursor))
            {
                publisher.Stop();
                nextCapture = DateTimeOffset.MinValue;
            }
            var sendingFallback = state.FallbackCapture && DateTimeOffset.UtcNow - lastFallbackSent < TimeSpan.FromSeconds(3);
            var controlling = control && (publisher.Video || sendingFallback);
            UpdateMonitoringNotice(controlling ? "ผู้ดูแลกำลังควบคุมเครื่อง" :
                publisher.Video || sendingFallback ? "กำลังส่งภาพหน้าจอ" : "กำลังเชื่อมต่อการแชร์จอ", controlling);
            if ((publisher.Mode != state.Capture || !publisher.Active) &&
                (publisher.RetryCapture || DateTimeOffset.UtcNow >= nextCapture))
            {
                nextCapture = DateTimeOffset.UtcNow.AddSeconds(3);
                try
                {
                    var ticket = await api.Post<MediaTicket>("api/media/ticket",
                        new MediaRequest($"desk-{config.DeviceId}", "publish"), lifetime.Token);
                    if (!ending && !desktopLocked && InteractiveDesktop.IsAvailable() &&
                        wantedMedia is { } latest && latest.Capture == state.Capture)
                        publisher.Start(api.Origin, ticket, latest.Capture, separateCursor: latest.SeparateCursor);
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or
                    System.ComponentModel.Win32Exception or InvalidDataException or System.Net.HttpListenerException) { }
            }
        }

        if (!ending && !desktopLocked && wantedMedia?.Broadcast == true && broadcast is { IsDisposed: false } current)
        {
            if (wantedMedia.BroadcastSnapshot is { } snapshot)
            {
                if (current.DisplayedSnapshot == snapshot) return;
                using var frame = new MemoryStream();
                await api.Download($"api/station/broadcast-snapshot/{snapshot}", frame, lifetime.Token);
                if (!ending && !desktopLocked && wantedMedia is { Broadcast: true, BroadcastSnapshot: var latest } &&
                    latest == snapshot && broadcast == current)
                {
                    frame.Position = 0;
                    current.ShowSnapshot(snapshot, frame);
                }
                return;
            }
            var ticket = await api.Post<MediaTicket>("api/media/ticket", new MediaRequest("teacher", "read"), lifetime.Token);
            if (!ending && !desktopLocked && wantedMedia is { Broadcast: true, BroadcastSnapshot: null } && broadcast == current)
                current.SetTicket(ticket);
        }
    }

    private void UpdateMonitoringNotice(string? message, bool controlling = false)
    {
        var monitoringText = message ?? "ไม่ได้ส่งภาพหน้าจอ";
        var tooltip = $"{ProductIdentity.Name} · {monitoringText}";
        if (tray.Text != tooltip)
        {
            tray.Text = tooltip;
            trayMonitoring.Text = $"สถานะการส่งภาพ: {monitoringText}";
            trayMonitoring.Image = controlling ? trayControlGlyph : message is not null ? traySharingGlyph : trayIdleGlyph;
            tray.Icon = StudentBrand.TrayIcon(message is not null, controlling);
        }

        monitoringActive = message is not null;
    }

    private void UpdateBroadcastPresentation(bool active, bool fullScreen, Guid? snapshot)
    {
        if (!active)
        {
            CloseBroadcast();
            return;
        }

        if (broadcast is null || broadcast.IsDisposed)
            broadcast = new BroadcastWindow(api.Origin, config.CertificateSha256, videoCache);
        broadcast.SetSnapshot(snapshot);
        broadcast.SetPresentation(fullScreen);
        if (!broadcast.Visible)
        {
            broadcast.Show();
            if (fullScreen) broadcast.Activate();
        }
    }

    private async Task StartHub()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try { await hub.StartAsync(timeout.Token); }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or OperationCanceledException or IOException) { }
    }

    private void Record(string type, string? value)
    {
        if (ending) return;
        try
        {
            outbox.Enqueue(new Activity(Guid.NewGuid().ToString("N"), type, value, session?.Id,
                DateTimeOffset.UtcNow, control));
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { home.Report("เขียนประวัติลงเครื่องไม่สำเร็จ"); }
        UpdatePendingLogs();
    }

    private async Task SampleActivity()
    {
        if (ending || Waiting || desktopLocked) return;
        var process = ForegroundEvents.Current();
        if (process is not null && !string.Equals(lastApp, process, StringComparison.OrdinalIgnoreCase))
        {
            lastApp = process;
            Record("app", process);
        }
        var logWeb = BrowserDomains.Supported(process);
        if (!logWeb && (tools.Access.Web == AccessMode.Open || !BrowserDomains.BlockAllTarget(process)))
        {
            if (process is not null) lastDomain = null;
            return;
        }
        if (readingDomain) return;
        var window = ForegroundEvents.ForegroundWindow();
        var revision = entryRevision;
        readingDomain = true;
        try
        {
            var previous = observedWebsite is { } site && site.Window == window ? site.Address : null;
            var filtering = tools.Access.Web != AccessMode.Open;
            var address = await Task.Run(() => browserDomains.Read(window, previous, filtering), lifetime.Token);
            if (!ending && !Waiting && !desktopLocked && revision == entryRevision &&
                ForegroundEvents.ForegroundWindow() == window)
            {
                observedWebsite = address is null ? null : (window, address);
                ReviewWebPolicy(process);
                if (blockSite?.IsNotice(address) == true) return;
                if (logWeb && address is not null && !string.Equals(address.Domain, lastDomain, StringComparison.OrdinalIgnoreCase))
                {
                    lastDomain = address.Domain;
                    Record("web", address.Domain);
                }
                var policy = tools.Access;
                if (address != null && policy.Web != AccessMode.Open && CanShowWebNotice &&
                    BrowserDomains.CanNavigate(process) && address.IsRestricted(policy) &&
                    EnsureBlockSite(policy) is { } siteHost)
                {
                    await Task.Run(() => browserDomains.TryRedirect(window, address, policy, siteHost,
                        () => !lifetime.IsCancellationRequested && !ending && !desktopLocked && !Waiting &&
                            revision == entryRevision && ReferenceEquals(policy, tools.Access)), lifetime.Token);
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally { readingDomain = false; }
    }

    private async Task UploadLogs()
    {
        flushing = true;
        nextUpload = DateTimeOffset.UtcNow.AddSeconds(3);
        try
        {
            var items = outbox.Read();
            if (items.Length == 0) return;
            if (!legacyHistory)
            {
                try
                {
                    var receipt = await api.Post<ActivityReceipt>("api/station/log-batch", items, lifetime.Token);
                    if (ending) return;
                    var rejected = items.Where(item => receipt.Rejected.Contains(item.Id)).Select(item => item.Id).ToArray();
                    var accepted = items.Where(item => receipt.Saved.Contains(item.Id) || rejected.Contains(item.Id)).ToArray();
                    if (accepted.Length == 0) return;
                    outbox.Acknowledge(accepted, rejected);
                    if (rejected.Length > 0) Program.Journal.Write("history_rejected", reason: $"{rejected.Length} entries");
                    return;
                }
                catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound)
                { legacyHistory = true; }
            }
            if (ending) return;
            var compatible = items.Where(item => item.Type != "runtime" && item.Type != "guest_login" &&
                (item.Type != "logout" || item.SessionId is not null)).ToArray();
            if (compatible.Length > 0)
                await api.Post("api/station/log", compatible, lifetime.Token);
            if (!ending) outbox.Acknowledge(items, items.Except(compatible).Select(item => item.Id).ToArray());
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!ending && error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest })
                home.Report("เซิร์ฟเวอร์ปฏิเสธประวัติ ค้างไว้ในเครื่อง");
        }
        finally
        {
            flushing = false;
            if (!ending) UpdatePendingLogs();
        }
    }

    private void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs args)
    {
        OnUi(() =>
        {
            if (args.Reason is Microsoft.Win32.SessionSwitchReason.SessionLock or Microsoft.Win32.SessionSwitchReason.SessionLogoff)
            {
                if (args.Reason == Microsoft.Win32.SessionSwitchReason.SessionLogoff && !Waiting)
                {
                    Record("logout", null);
                    entryRevision++;
                    session = null;
                    guest = false;
                }
                desktopLocked = true;
                Record("runtime", "windows_lock");
                ReleaseEntry();
                StopMedia();
            }
            else if (args.Reason is Microsoft.Win32.SessionSwitchReason.SessionUnlock or Microsoft.Win32.SessionSwitchReason.SessionLogon)
            {
                desktopLocked = false;
                Record("runtime", "windows_unlock");
                ReviewEntry(takeFocus: true);
            }
        });
    }

    private bool OnUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated || ending) return false;
        try { BeginInvoke(() => { if (!ending) action(); }); return true; }
        catch (InvalidOperationException) { return false; }
    }

    private void UpdatePendingLogs()
    {
        try { pendingLogs = outbox.HasPending(); }
        catch (Microsoft.Data.Sqlite.SqliteException) { return; }
        UpdateStatus();
    }

    private void StopMedia(bool clearPolicies = false)
    {
        wantedMedia = null;
        cursorTimer.Stop();
        lastCursor = null;
        control = false;
        if (clearPolicies || desktopLocked || ending || !classroomLocks.Timed) classroomLocks.Release();
        tools.Suspend(clearPolicies);
        if (clearPolicies || desktopLocked || ending) DismissRestrictedApp();
        if (clearPolicies || desktopLocked || ending)
        {
            observedWebsite = null;
            webNotice.Hide();
        }
        if (clearPolicies || ending) screenNotices.Clear();
        else if (desktopLocked || Waiting) screenNotices.Hide();
        if (publisher.Mode != "off") publisher.Stop();
        UpdateMonitoringNotice(null);
        CloseBroadcast();
    }

    private void NotifyFromTeacher(string text)
    {
        if (ending) return;
        AppendChat("ผู้ดูแล · " + text);
        tray.ShowBalloonTip(5000, ProductIdentity.Name, text, ToolTipIcon.Info);
    }

    private void SetAudioNotice(bool sharing) => trayAudio.Available = !ending && sharing;

    private void ReviewPolicies() => ReviewPolicies(ForegroundEvents.Current());

    private void PolicyChanged()
    {
        blockSite?.Update(tools.Access);
        ReviewPolicies();
        if (!ending && tools.Access.Web != AccessMode.Open)
            _ = SampleActivity();
    }

    private BlockNoticeSite? EnsureBlockSite(AccessSettings policy)
    {
        if (blockSite != null || Environment.TickCount64 < siteRetryAt) return blockSite;
        try { return blockSite = new BlockNoticeSite(policy); }
        catch (System.Net.Sockets.SocketException error)
        {
            siteRetryAt = Environment.TickCount64 + 15_000;
            Program.Journal.Write("web_notice_listener_failed", error: error);
            return null;
        }
    }

    private bool CanShowWebNotice => !Waiting && !desktopLocked && restrictedApp is null &&
        !classroomLocks.Applied.HasFlag(StationLocks.Screen) &&
        !(broadcast is { IsDisposed: false } && wantedMedia?.BroadcastFullScreen == true);

    private void ReviewPolicies(string? name)
    {
        ReviewAppPolicy(name);
        ReviewWebPolicy(name);
    }

    private void ReviewWebPolicy(string? name)
    {
        var access = tools.Access;
        if (ending || access.Web == AccessMode.Open)
        {
            if (!ending) webTimer.Stop();
            webNotice.Dispose();
            return;
        }
        webTimer.Start();
        if (!CanShowWebNotice)
        {
            webNotice.Hide();
            return;
        }

        var window = ForegroundEvents.ForegroundWindow();
        var address = observedWebsite is { } site && site.Window == window
            ? site.Address : null;
        if (blockSite?.IsNotice(address) == true) webNotice.Hide();
        else webNotice.Update(window, name, access, address);
    }

    private void ReviewAppPolicy(string? name)
    {
        if (Waiting || ending || desktopLocked || classroomLocks.Applied.HasFlag(StationLocks.Screen))
        {
            DismissRestrictedApp();
            return;
        }
        if (name is null)
        {
            if (restrictedApp?.Tag is string previous && tools.AllowsApp(previous)) DismissRestrictedApp();
            return;
        }
        if (tools.AllowsApp(name))
        {
            DismissRestrictedApp();
            return;
        }
        if (restrictedApp?.Tag is string same && same == name)
        {
            restrictedApp.Activate();
            return;
        }
        DismissRestrictedApp();
        var window = new RestrictedApplicationWindow(name, ForegroundEvents.CurrentScreen(), () =>
        {
            DismissRestrictedApp();
            home.ShowHome();
        });
        window.FormClosing += (_, args) =>
        {
            if (args.CloseReason == CloseReason.UserClosing && ReferenceEquals(restrictedApp, window))
                args.Cancel = true;
        };
        restrictedApp = window;
        window.Show();
        window.Activate();
    }

    private void DismissRestrictedApp()
    {
        var window = restrictedApp;
        restrictedApp = null;
        window?.Dispose();
    }

    private void CloseBroadcast()
    {
        var current = broadcast;
        broadcast = null;
        if (current is { IsDisposed: false }) current.EndBroadcast();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!ending && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        ending = true;
        timer.Stop();
        webTimer.Dispose();
        blockSite?.Dispose();
        webNotice.Dispose();
        fallbackTimer.Stop();
        fallbackTimer.Dispose();
        lifetime.Cancel();
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        foreground?.Dispose();
        StopMedia(clearPolicies: !probingStartup);
        cursorTimer.Dispose();
        ReleaseEntry();
        classroomLocks.Dispose();
        powerCountdown.Dispose();
        tools.Dispose(clearWebPolicy: !probingStartup);
        var menu = tray.ContextMenuStrip;
        tray.Dispose();
        menu?.Dispose();
        _ = hub.DisposeAsync();
        outbox.Dispose();
        publisher.Dispose();
        api.Dispose();
        base.OnFormClosing(e);
    }
}

internal class StatusBadge : Form
{
    private const uint KeepPositionWithoutActivation = 0x0001 | 0x0002 | 0x0010;

    protected override bool ShowWithoutActivation => true;

    public void KeepAbovePresentation()
    {
        if (Visible) SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, KeepPositionWithoutActivation);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y,
        int width, int height, uint flags);

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            return parameters;
        }
    }
}

internal sealed class BroadcastWindow : Form
{
    private const int NoCloseSystemMenu = 0x0200;
    private static readonly Color Background = Color.FromArgb(16, 22, 24);
    private readonly WebView2 web = new()
    {
        Dock = DockStyle.Fill, TabStop = false, AllowExternalDrop = false, DefaultBackgroundColor = Background
    };
    private readonly Label playbackError = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
        ForeColor = Color.White, BackColor = Background, Visible = false
    };
    private readonly PictureBox stillImage = new()
    {
        Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Background,
        Visible = false, TabStop = false
    };
    private PlayerBridge? bridge;
    private MediaTicket? latest;
    private Guid? requestedSnapshot;
    public Guid? DisplayedSnapshot { get; private set; }
    private bool fullScreen;
    private bool ending;
    private Rectangle windowedBounds;
    private FormWindowState windowedState;

    public BroadcastWindow(Uri origin, string? certificateSha256, string videoCache)
    {
        Text = "หน้าจอผู้ดูแล";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(400, 260);
        ClientSize = new Size(960, 570);
        BackColor = Background;
        Controls.Add(web);
        Controls.Add(playbackError);
        Controls.Add(stillImage);
        Shown += async (_, _) =>
        {
            if (fullScreen) CoverDisplay();
            try
            {
                var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: videoCache);
                if (IsDisposed) return;
                await web.EnsureCoreWebView2Async(environment);
                if (IsDisposed) return;
                web.CoreWebView2.ProcessFailed += (_, _) => ShowPlaybackError("ภาพจากผู้ดูแลขัดข้อง");
                bridge = new PlayerBridge(web.CoreWebView2, origin, certificateSha256, expanded: true, presentation: true);
                bridge.MessageReceived += message =>
                {
                    if (requestedSnapshot is null && message is { Id: "teacher", Kind: "state", State: "live" or "fallback" })
                    {
                        playbackError.Visible = false;
                        ClearSnapshot();
                    }
                };
                UpdateFeed();
            }
            catch (Exception)
            {
                ShowPlaybackError("เปิดภาพจากผู้ดูแลไม่ได้");
            }
        };
    }

    public void SetTicket(MediaTicket ticket)
    {
        latest = ticket;
        UpdateFeed();
    }

    public void SetSnapshot(Guid? id)
    {
        if (requestedSnapshot == id) return;
        requestedSnapshot = id;
        latest = null;
    }

    public void ShowSnapshot(Guid id, Stream stream)
    {
        if (requestedSnapshot != id) return;
        using var decoded = Image.FromStream(stream);
        var next = new Bitmap(decoded);
        var previous = stillImage.Image;
        stillImage.Image = next;
        previous?.Dispose();
        DisplayedSnapshot = id;
        playbackError.Visible = false;
        stillImage.Visible = true;
        stillImage.BringToFront();
        bridge?.SetFeeds([]);
    }

    private void ClearSnapshot()
    {
        if (DisplayedSnapshot is null) return;
        stillImage.Visible = false;
        var previous = stillImage.Image;
        stillImage.Image = null;
        previous?.Dispose();
        DisplayedSnapshot = null;
    }

    private void UpdateFeed()
    {
        if (latest is { } ticket) bridge?.SetFeeds([new("teacher", "ภาพสดจากผู้ดูแล", ticket.Path, ticket.Token, true)]);
    }

    private void ShowPlaybackError(string message)
    {
        if (IsDisposed || ending || stillImage.Visible) return;
        playbackError.Text = message;
        playbackError.Visible = true;
        playbackError.BringToFront();
    }

    private void CoverDisplay()
    {
        var bounds = (Screen.PrimaryScreen ?? Screen.FromControl(this)).Bounds;
        if (Bounds != bounds) Bounds = bounds;
    }

    public void SetPresentation(bool showFullScreen)
    {
        if (fullScreen == showFullScreen)
        {
            if (fullScreen) CoverDisplay();
            return;
        }
        var wasVisible = Visible;
        fullScreen = showFullScreen;
        if (fullScreen)
        {
            windowedState = WindowState;
            windowedBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            if (!wasVisible)
            {
                var area = (Screen.PrimaryScreen ?? Screen.FromControl(this)).WorkingArea;
                windowedBounds.Size = new Size(Math.Min(windowedBounds.Width, area.Width),
                    Math.Min(windowedBounds.Height, area.Height));
                windowedBounds.Location = new Point(area.Left + (area.Width - windowedBounds.Width) / 2,
                    area.Top + (area.Height - windowedBounds.Height) / 2);
            }
            StartPosition = FormStartPosition.Manual;
            WindowState = FormWindowState.Normal;
            ControlBox = false;
            MinimizeBox = false;
            MaximizeBox = false;
            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            CoverDisplay();
        }
        else
        {
            TopMost = false;
            FormBorderStyle = FormBorderStyle.Sizable;
            ControlBox = true;
            MinimizeBox = true;
            MaximizeBox = true;
            Bounds = windowedBounds;
            WindowState = windowedState;
        }
        if (wasVisible && !Visible) Show();
        if (wasVisible && fullScreen) Activate();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ClassStyle |= NoCloseSystemMenu;
            return parameters;
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && !ending) e.Cancel = true;
        base.OnFormClosing(e);
    }

    public void EndBroadcast()
    {
        ending = true;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) ClearSnapshot();
        base.Dispose(disposing);
    }
}
