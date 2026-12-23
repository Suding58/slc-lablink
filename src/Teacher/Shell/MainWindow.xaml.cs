using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Classroom.Client;
using Classroom.Desktop;
using Microsoft.Web.WebView2.Core;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class MainWindow : Window
{
    private sealed record DeskRow(string Id, string Name, string Description, bool Online, string State, string User);

    private ClassroomApi? api;
    private StationAudioPlayback? audio;
    private TeacherServer? localServer;
    private Uri? configuredLanOrigin;
    private bool automaticLan;
    private readonly System.Threading.CancellationTokenSource lifetime = new();
    private ScreenPublisher? publisher;
    private PlayerBridge? playerBridge;
    private CoreWebView2Environment? webEnvironment;
    private CoreWebView2? playerWeb;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private Desk[] desks = [];
    private Dictionary<string, Feed> lastFeeds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StationLocks> deskLocks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeskLock> timedDeskLocks = new(StringComparer.Ordinal);
    private DateTimeOffset lastPlan;
    private ScreenWindow? viewer;
    private readonly record struct QueuedInput(ScreenWindow Sender, int Revision, InputAction Action, long Enqueued);
    private readonly Queue<QueuedInput> pendingInput = new();
    private QueuedInput? pendingMove;
    private bool sendingInput;
    private string? certificatePin;
    private int viewerRevision;
    private bool broadcast;
    private bool broadcastFullScreen;
    private BroadcastSource broadcastSource;
    private WindowFrames? compatibilityFrames;
    private bool refreshing;
    private bool refreshingChat;
    private bool refreshAgain;
    private string? lastRefreshWarning;
    private bool closing;

    public MainWindow()
    {
        Title = ProductIdentity.WindowTitle(typeof(MainWindow).Assembly);
        BuildLayout();
        timer.Tick += async (_, _) => await Task.WhenAll(Refresh(), RefreshEnrollment());
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) UpdateOverviewStreaming();
        };
        Opened += OnLoaded;
        Activated += (_, _) => ShowEnrollmentPrompt();
        Closing += (_, _) => Stop();
    }

    private async void OnLoaded(object? sender, EventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs()[1..];
        if (this.TryGetPlatformHandle() is { } platform)
            WindowsTaskbar.SetWindow(platform.Handle, "Teacher", ProductIdentity.TeacherDisplayName, arguments.FirstOrDefault());
        SignInButton.IsEnabled = false;
        try
        {
            var config = Config.Read(arguments, "teacher.json");
            certificatePin = config.CertificateSha256;
            configuredLanOrigin = new Uri(config.Origin);
            automaticLan = TeacherServer.DynamicLan(config);
            api = TeacherServer.CreateApi(config);
            audio = new StationAudioPlayback(api);
            captureExecutable = config.Ffmpeg;
            publisher = new ScreenPublisher(config.Ffmpeg, config.CertificateSha256, config.GdiCapture);
            if (config.LocalHost is { } host)
            {
                localServer = new TeacherServer();
                await localServer.Start(api, host, lifetime.Token, automaticLan);
                if (closing) return;
            }
            var webCache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClassroomMvp", "teacher-webview");
            webEnvironment = await CoreWebView2Environment.CreateAsync(userDataFolder: webCache);
            if (closing) return;
            serverState = config.LocalHost is not null ? "เซิร์ฟเวอร์พร้อม" : "พร้อมเข้าสู่ระบบ";
            serverTone = StatusTone.Ready;
            UpdateStrip();
            SignInButton.IsEnabled = true;
        }
        catch (Exception error)
        {
            localServer?.Dispose();
            if (!closing)
            {
                Program.Journal.Write("startup_error", error: error);
                serverState = "เซิร์ฟเวอร์ไม่พร้อม";
                serverTone = StatusTone.Error;
                ShowFeedback(error.Message);
            }
        }
    }

    private async Task StartPlayer()
    {
        if (playerBridge is not null || webEnvironment is null || api is null) return;
        playerWeb = await Player.Initialize(webEnvironment).WaitAsync(lifetime.Token);
        playerWeb.Profile.PreferredColorScheme = theme.Dark ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
        playerBridge = new PlayerBridge(playerWeb, api.Origin, certificatePin);
        playerBridge.MessageReceived += PlayerMessage;
        SendOverviewOptions();
    }

    private async void OnSignIn(object? sender, RoutedEventArgs args)
    {
        if (api is null || !SignInButton.IsEnabled || closing) return;
        SignInButton.IsEnabled = false;
        try
        {
            var result = await api.Post<TeacherToken>("api/teacher/login",
                new Login(UserName.Text?.Trim() ?? "", Password.Text ?? ""), lifetime.Token);
            if (closing) return;
            api.Token = result.Token;
            Password.Text = "";
            Password.RevealPassword = false;
            WindowFeedback.Clear(this);
            OpenPage("live");
            SetSignedIn(true);
            var enrollment = RefreshEnrollment();
            timer.Start();
            await StartPlayer();
            await Task.WhenAll(Refresh(), enrollment);
        }
        catch (Exception error)
        {
            if (!closing && api.Token is not null) ClearSession();
            if (!closing) ShowFeedback(error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }
                ? "ชื่อบัญชีหรือรหัสผ่านไม่ถูกต้อง" : Friendly(error));
        }
        finally { SignInButton.IsEnabled = true; }
    }

    private async Task Refresh()
    {
        if (api?.Token is null || publisher is null || playerBridge is null || closing) return;
        if (refreshing)
        {
            refreshAgain = true;
            return;
        }
        refreshing = true;
        var credential = api.Token;
        try
        {
            var latest = await api.Get<Desk[]>("api/teacher/desks");
            if (closing || credential != api.Token) return;
            if (page == "chat" && !refreshingChat) _ = RefreshChat(api);
            if (!desks.SequenceEqual(latest))
            {
                desks = latest;
                RefreshDeskList();
                UpdateChatTargets();
            }

            var online = desks.Where(d => d.Online).ToArray();
            // History hides the thumbnails without ending their streams.
            var keepOverview = OverviewStreaming;
            var currentViewer = viewer;
            var focusedDesk = desks.FirstOrDefault(d => d.Id == currentViewer?.DeviceId);
            currentViewer?.UpdateDesk(focusedDesk);
            var currentFocus = currentViewer?.IsStreaming == true && focusedDesk?.Online == true ? focusedDesk.Id : null;
            foreach (var expired in timedDeskLocks.Values.Where(item => item.Expires <= DateTimeOffset.UtcNow).ToArray())
                timedDeskLocks.Remove(expired.Device);
            var locks = deskLocks.Where(item => !timedDeskLocks.ContainsKey(item.Key))
                .Select(item => new DeskLock(item.Key, item.Value)).Concat(timedDeskLocks.Values).ToArray();
            var currentControl = currentFocus is not null && currentViewer!.ControlRequested &&
                !locks.Any(item => item.Device == currentFocus);
            var native = currentFocus is not null && currentViewer!.NativeResolution;
            var targetDesks = keepOverview ? online : currentFocus is not null && focusedDesk is not null ? [focusedDesk] : [];
            var revision = viewerRevision;
            var currentBroadcast = broadcast;
            var currentFullScreen = currentBroadcast && broadcastFullScreen;
            var sourceProblem = BroadcastLives && !broadcastControlsOpen ? broadcastSource.Problem : null;
            var currentLive = BroadcastLives && !broadcastControlsOpen && sourceProblem is null;
            if (sourceProblem is not null)
            {
                publisher.Stop();
                StopBroadcastFallback();
            }
            var stills = broadcastSnapshots.Select(item => new BroadcastStill(item.Key, item.Value.Id)).ToArray();
            var snapshots = broadcastSnapshots.Values.DistinctBy(snapshot => snapshot.Id).ToArray();
            var shareRevision = broadcastRevision;
            await SendViewPlan(api,
                new ViewPlan(targetDesks.Select(d => d.Id).ToArray(), currentFocus, currentControl, currentBroadcast,
                    native, currentFullScreen, locks,
                    SeparateCursor: currentFocus is not null, BroadcastTargets: broadcastTargets,
                    BroadcastStills: stills), snapshots, shareRevision);
            if (closing || credential != api.Token) return;
            lastPlan = DateTimeOffset.UtcNow;
            currentViewer?.SetConnection(true);

            string? broadcastStatus = broadcastSource.Handle != 0 && !publisher.Active && publisher.Error is not null
                ? "จับภาพหน้าต่างไม่ได้ · ตรวจว่าหน้าต่างต้นทางแสดงเนื้อหาอยู่" : null;
            if (shareRevision == broadcastRevision && currentLive && !publisher.Active)
            {
                try
                {
                    var ticket = await api.Post<MediaTicket>("api/media/ticket", new MediaRequest("teacher", "publish"));
                    if (!closing && credential == api.Token && shareRevision == broadcastRevision && broadcastSource.Problem is null)
                        publisher.Start(api.Origin, ticket, "broadcast", broadcastSource.Handle,
                            windowFrames: compatibilityFrames is { } frames ? frames.Video : null);
                }
                catch (Exception error) when (IsTemporary(error) || error is Win32Exception)
                {
                    broadcastStatus = "กำลังลองส่งหน้าจอผู้ดูแลใหม่";
                }
            }
            else if (shareRevision == broadcastRevision && !currentLive) publisher.Stop();
            if (shareRevision == broadcastRevision && currentLive) _ = UpdateBroadcastFallback(api, credential);

            var feeds = await Task.WhenAll(targetDesks.Select(async desk =>
            {
                var focused = currentFocus == desk.Id;
                var controls = currentControl && focused;
                try
                {
                    var ticket = await api.Post<MediaTicket>("api/media/ticket", new MediaRequest($"desk-{desk.Id}", "read"));
                    return new Feed(desk.Id, $"{desk.Name} · {desk.StudentLabel()}", ticket.Path, ticket.Token,
                        focused, controls && !desk.DesktopUnavailable, desk.ExtendedViewer, native && focused, Address: desk.Address,
                        Paused: desk.DesktopUnavailable, DesktopUnavailable: desk.DesktopUnavailable,
                        SeparateCursor: focused && desk.CursorSeparated);
                }
                catch (Exception error) when (IsTemporary(error))
                {
                    return lastFeeds.TryGetValue(desk.Id, out var previous) &&
                        previous.NativeCapture == (native && focused)
                            ? previous with { Focus = focused, Control = controls && !desk.DesktopUnavailable, Address = desk.Address,
                                Paused = desk.DesktopUnavailable, DesktopUnavailable = desk.DesktopUnavailable } : null;
                }
            }));
            if (closing || credential != api.Token || revision != viewerRevision) return;
            lastFeeds = feeds.OfType<Feed>().ToDictionary(feed => feed.Id, StringComparer.Ordinal);
            playerBridge.SetFeeds(OverviewFeeds());
            currentViewer?.SetFeed(lastFeeds.Values.FirstOrDefault(feed => feed.Focus));
            onlineCount = online.Length;
            totalCount = desks.Length;
            managementPage?.UpdateDesks(desks);
            serverState = "เซิร์ฟเวอร์พร้อม";
            serverTone = StatusTone.Ready;
            lastRefreshWarning = null;
            var audience = online.Where(desk => ReceivesBroadcast(desk.Id)).ToArray();
            var frozenCount = audience.Count(desk => broadcastSnapshots.ContainsKey(desk.Id));
            var liveCount = audience.Length - frozenCount;
            var oldStudents = currentBroadcast ? audience.Count(desk => !desk.PresentationModes) : 0;
            var broadcastLabel = currentFullScreen ? "กำลังส่งหน้าจอผู้ดูแลแบบเต็มจอ" : "กำลังส่งหน้าจอผู้ดูแลแบบหน้าต่าง";
            if (compatibilityFrames != null) broadcastLabel += " · โหมดเข้ากันได้";
            broadcastLabel += $" · ส่งสด {liveCount} เครื่อง";
            if (frozenCount > 0) broadcastLabel += $" · ภาพค้าง {frozenCount} เครื่อง";
            if (oldStudents > 0) broadcastLabel += $" · {oldStudents} เครื่องต้องอัปเดตเพื่อใช้โหมดแชร์รุ่นใหม่";
            broadcastLine = shareRevision == broadcastRevision && currentBroadcast
                ? sourceProblem is not null ? sourceProblem
                    : !currentLive ? $"กำลังแสดงภาพค้าง · {frozenCount} เครื่อง"
                    : BroadcastFallbackActive ? $"{broadcastLabel} · มีผู้รับผ่าน HTTPS"
                    : broadcastStatus ?? (publisher.Video ? broadcastLabel : "กำลังเริ่มส่งภาพจากเครื่องผู้ดูแล") : null;
            UpdateStrip();
        }
        catch (Exception error)
        {
            if (closing || credential != api.Token) return;
            var expiredSignIn = error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized };
            if (IsTemporary(error))
            {
                serverState = "กำลังเชื่อมต่อใหม่";
                serverTone = StatusTone.Attention;
                onlineCount = null;
                broadcastLine = null;
            }
            viewer?.SetConnection(false);
            if (expiredSignIn || DateTimeOffset.UtcNow - lastPlan > TimeSpan.FromSeconds(9))
            {
                publisher.Stop();
                viewer?.SetFeed(null);
                lastFeeds.Clear();
                if (!expiredSignIn)
                {
                    desks = desks.Select(desk => desk with
                    {
                        Online = false, Student = null, StudentName = null, StudentClassroom = null,
                        Video = false, VideoError = null, AppliedLocks = StationLocks.None, Entry = EntryState.Unknown
                    }).ToArray();
                    RefreshDeskList();
                    UpdateChatTargets();
                    managementPage?.UpdateDesks(desks);
                    playerBridge.SetFeeds(OverviewFeeds());
                }
            }
            if (expiredSignIn)
            {
                ClearSession();
            }
            if (expiredSignIn) ShowFeedback("เซสชันหมดอายุ กรุณาเข้าสู่ระบบอีกครั้ง");
            else if (!IsTemporary(error))
            {
                var message = Friendly(error);
                if (lastRefreshWarning != message) ShowFeedback(message);
                lastRefreshWarning = message;
            }
            UpdateStrip();
        }
        finally
        {
            refreshing = false;
            UpdateBroadcastButton();
            if (refreshAgain && !closing)
            {
                refreshAgain = false;
                _ = Refresh();
            }
        }
    }

    private static bool IsTemporary(Exception error) =>
        error is OperationCanceledException ||
        error is HttpRequestException request &&
            (request.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                (int)request.StatusCode >= 500);

    private async void PlayerMessage(PlayerMessage message)
    {
        if (!signedIn || message.Id is not { } id) return;
        if (message.Kind == "state") { UpdateOverviewFrame(id, message.State); return; }
        if (page != "live" || message.Kind is not ("select" or "open" or "manage" or "rename") ||
            desks.FirstOrDefault(d => d.Id == message.Id) is not { } desk) return;
        SelectOverviewDesk(desk.Id);
        if (message.Kind == "select") return;
        if (message.Kind == "open") OpenScreen(desk);
        else if (message.Kind == "rename") await RenameStation(desk);
        else
        {
            OpenPage("manage");
            managementPage?.SelectDesk(desk.Id);
        }
    }

    private async void SendInput(ScreenWindow sender, InputAction input)
    {
        if (!ReferenceEquals(viewer, sender) || !sender.CanSendInput || api?.Token is null) return;
        var next = new QueuedInput(sender, sender.InputRevision, input, Stopwatch.GetTimestamp());
        while (pendingInput.TryPeek(out var queued) && Stopwatch.GetElapsedTime(queued.Enqueued) > TimeSpan.FromMilliseconds(350))
            pendingInput.Dequeue();
        if (input.Kind == "move") pendingMove = next;
        else
        {
            if (pendingInput.Count >= 16) return;
            pendingMove = null;
            pendingInput.Enqueue(next);
        }
        if (sendingInput) return;
        sendingInput = true;
        try
        {
            while (pendingInput.Count > 0 || pendingMove is not null)
            {
                var command = pendingInput.TryDequeue(out var queuedCommand) ? queuedCommand : pendingMove!.Value;
                if (command.Action.Kind == "move") pendingMove = null;
                if (closing || api is not { Token: not null } service) break;
                if (!ReferenceEquals(viewer, command.Sender) || !command.Sender.CanSendInput ||
                    command.Revision != command.Sender.InputRevision ||
                    Stopwatch.GetElapsedTime(command.Enqueued) > TimeSpan.FromMilliseconds(350)) continue;
                using var timeout = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(550));
                await service.Post($"api/teacher/input/{command.Sender.DeviceId}", command.Action, timeout.Token);
            }
        }
        catch (Exception error)
        {
            pendingInput.Clear();
            pendingMove = null;
            if (!closing && viewer?.CanSendInput == true)
                ShowFeedback(error is OperationCanceledException ? "ส่งคำสั่งควบคุมไม่ทัน กรุณาลองอีกครั้ง" : Friendly(error));
        }
        finally { sendingInput = false; }
    }

    private async Task<bool> SelectScreen()
    {
        var options = BroadcastSource.ListWindows();
        var choices = new ListBox
        {
            ItemsSource = options, SelectedIndex = 0, MaxHeight = 190, MinHeight = 92,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<(BroadcastSource Source, string Title)>((item, _) =>
                Row(10, IconFor(item.Source.Handle == 0 ? "monitor" : "devices"), theme.Text(item.Title, 15)))
        };
        var mode = new ComboBox
        {
            ItemsSource = new[] { "หน้าต่าง · ย่อและปรับขนาดได้", "เต็มจอ · รับชมอย่างเดียว" },
            SelectedIndex = broadcastFullScreen ? 1 : 0,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };
        Avalonia.Automation.AutomationProperties.SetName(mode, "รูปแบบการรับชม");
        var hint = theme.Text("", 13, theme.Muted);
        void UpdateHint() => hint.Text = mode.SelectedIndex == 1
            ? "ภาพจะแสดงเต็มจอที่เครื่องผู้ใช้ และผู้ใช้รับชมอย่างเดียวในช่วงที่ส่งจอ"
            : "ผู้ใช้ย่อหรือปรับขนาดหน้าต่างรับชมได้";
        mode.SelectionChanged += (_, _) => UpdateHint();
        UpdateHint();
        var audience = CreateBroadcastAudience(null);
        var compatibility = new CheckBox
        {
            Content = "โหมดเข้ากันได้ · ใช้เมื่อแชร์หน้าต่างแล้วภาพขาว", IsVisible = false
        };
        var confirm = theme.Action("เริ่มส่งจอ", "screen-share", true);
        confirm.IsDefault = true;
        var cancel = theme.Action("ยกเลิก", "close-circle");
        var actions = Row(8, cancel, confirm);
        actions.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        var dialog = Dialog("ส่งจอผู้ดูแล", Column(13,
            Row(10, IconFor("screen-share", 27), theme.Text("ส่งจอผู้ดูแล", 25, bold: true)),
            theme.GlassCard(Column(8, theme.Text("แหล่งภาพ", 17, bold: true), choices, compatibility,
                theme.Text("แชร์ตามแท็บที่เปิดอยู่ในหน้าต่างนั้น หากต้องการแชร์แท็บเดียว ให้ลากแท็บออกเป็นหน้าต่างแยกก่อนเลือก", 13, theme.Muted)),
                13, new Thickness(12)),
            theme.GlassCard(Column(8, theme.Text("รูปแบบการรับชม", 17, bold: true), mode, hint), 13, new Thickness(12)),
            audience.View,
            actions));
        dialog.Width = 555;
        dialog.Icon = WindowIcon();
        choices.SelectionChanged += (_, _) =>
        {
            confirm.IsEnabled = choices.SelectedIndex >= 0;
            compatibility.IsVisible = choices.SelectedIndex > 0;
        };
        cancel.Click += (_, _) => dialog.Close(false);
        confirm.Click += (_, _) =>
        {
            if (choices.SelectedIndex < 0) return;
            if (options[choices.SelectedIndex].Source.Problem is { } problem)
            {
                audience.Hint.Text = problem;
                return;
            }
            if (audience.ReadTargets() is { Length: 0 })
            {
                audience.Hint.Text = "เลือกอย่างน้อยหนึ่งเครื่อง";
                return;
            }
            dialog.Close(true);
        };
        if (!await dialog.ShowDialog<bool>(this) || choices.SelectedIndex < 0 || mode.SelectedIndex < 0) return false;
        broadcastSource = options[choices.SelectedIndex].Source;
        broadcastSource.Present();
        try
        {
            compatibilityFrames = await WindowFrames.Select(broadcastSource, captureExecutable,
                compatibility.IsChecked == true, lifetime.Token);
            if (compatibilityFrames != null)
                Program.Journal.Write("broadcast_window_compatibility", reason: compatibility.IsChecked == true ? "selected" : "automatic");
        }
        catch (InvalidOperationException failure)
        {
            ShowFeedback(failure.Message);
            Program.Journal.Write("broadcast_window_probe_failed", error: failure);
            return false;
        }
        broadcastFullScreen = mode.SelectedIndex == 1;
        broadcastTargets = audience.ReadTargets();
        return true;
    }

    private void OpenSelected()
    {
        if (DeskList.SelectedItem is DeskRow row && desks.FirstOrDefault(d => d.Id == row.Id) is { } desk)
            OpenScreen(desk);
    }

    private async void OnLockSettings(object? sender, RoutedEventArgs e)
    {
        var eligible = desks.Where(desk => (desk.Online && desk.LockControls) || deskLocks.ContainsKey(desk.Id) || timedDeskLocks.ContainsKey(desk.Id)).ToArray();
        if (eligible.Length == 0)
        {
            ShowFeedback($"ยังไม่มีเครื่องออนไลน์ที่รองรับการล็อก ให้อัปเดต {ProductIdentity.Name} บนเครื่องผู้ใช้ก่อน");
            return;
        }

        var selected = desks.FirstOrDefault(desk => desk.Id == (DeskList.SelectedItem as DeskRow)?.Id);
        var targets = new List<(string Name, Desk[] Desks)>();
        foreach (var desk in eligible.OrderByDescending(desk => desk.Id == selected?.Id))
            targets.Add((desk.Name, [desk]));
        var group = eligible.Where(desk => desk.ServiceIssue is null).ToArray();
        if (group.Length > 1)
            targets.Add(($"ทุกเครื่องที่พร้อม ({group.Length})", group));
        var target = new ComboBox { ItemsSource = targets.Select(item => item.Name).ToArray(),
            SelectedIndex = 0, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        CheckBox LockOption(string name, string icon) => new()
        {
            Content = Row(8, IconFor(icon), theme.Text(name, 15)), MinHeight = 35,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };
        var screen = LockOption("ล็อกหน้าจอเต็มจอ", "monitor");
        var mouse = LockOption("ล็อกเมาส์", "cursor");
        var keyboard = LockOption("ล็อกคีย์บอร์ด", "keyboard");
        var duration = new ComboBox { ItemsSource = new[] { "จนกว่าจะปลดล็อก", "1 นาที", "5 นาที", "15 นาที", "30 นาที", "60 นาที" },
            SelectedIndex = 0, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        int[] minuteChoices = [0, 1, 5, 15, 30, 60];
        var apply = theme.Action("ล็อกตามที่เลือก", "lock", true);
        var unlock = theme.Action("ปลดล็อกทั้งหมด", "lock-unlocked");
        var close = theme.Action("ปิด", "close-circle");
        var actions = Row(8, close, unlock, apply);
        actions.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        var result = theme.Text("", 14, theme.Muted, bold: true);
        var resultRows = DesktopTheme.Column(3);
        var resultCard = theme.GlassCard(DesktopTheme.Column(5, result,
            new ScrollViewer { Content = resultRows, MaxHeight = 170 }), 12, new Thickness(12));
        resultCard.IsVisible = false;
        var dialog = Dialog("ล็อกเครื่องผู้ใช้", Column(12,
            Row(9, IconFor("lock", 25), theme.Text("ล็อกเครื่องผู้ใช้", 24, bold: true)),
            theme.GlassCard(Column(7, theme.Text("เครื่องที่จะใช้คำสั่ง", 16, bold: true), target), 13, new Thickness(13)),
            theme.GlassCard(Column(5, theme.Text("สิ่งที่จะล็อก", 16, bold: true), screen, mouse, keyboard, theme.Text("ปลดล็อกอัตโนมัติ", 13, theme.Muted), duration),
                13, new Thickness(13)), resultCard, actions));
        dialog.Width = 510;

        void ShowSelection()
        {
            apply.IsEnabled = unlock.IsEnabled = target.SelectedIndex >= 0;
            var wanted = target.SelectedIndex < 0 ? StationLocks.None : targets[target.SelectedIndex].Desks
                .Select(desk => timedDeskLocks.GetValueOrDefault(desk.Id)?.Locks ?? deskLocks.GetValueOrDefault(desk.Id)).Aggregate(StationLocks.All, (left, right) => left & right);
            screen.IsChecked = wanted.HasFlag(StationLocks.Screen);
            mouse.IsChecked = wanted.HasFlag(StationLocks.Mouse);
            keyboard.IsChecked = wanted.HasFlag(StationLocks.Keyboard);
        }

        Desk[] sentTo = [];
        var skipped = new Dictionary<string, (string Label, string Color)>();
        var expected = StationLocks.None;
        (string Name, string Label, string Color)[] displayed = [];
        DateTimeOffset issuedAt = default;
        var updates = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void ShowResults()
        {
            if (sentTo.Length == 0) return;
            var current = desks.ToDictionary(desk => desk.Id);
            var states = sentTo.Select(original =>
            {
                if (skipped.TryGetValue(original.Id, out var reason)) return (original.Name, reason.Label, reason.Color);
                var desk = current.GetValueOrDefault(original.Id);
                if (desk?.Online != true) return (original.Name, "ออฟไลน์", theme.Muted);
                if (!desk.LockControls) return (original.Name, "รุ่นนี้ยังไม่รองรับ", theme.Warn);
                if (lastPlan >= issuedAt && desk.AppliedLocks == expected)
                    return (original.Name, expected == StationLocks.None ? "ปลดล็อกแล้ว" : "ล็อกแล้ว", theme.Success);
                return DateTimeOffset.UtcNow - issuedAt >= TimeSpan.FromSeconds(9)
                    ? (original.Name, "ยังไม่เห็นผลจากเครื่อง", theme.Warn)
                    : (original.Name, "กำลังรอผล", theme.Muted);
            }).ToArray();
            var command = expected == StationLocks.None ? "ปลดล็อกทั้งหมด" : LockCaption(expected);
            var summary = string.Join(" · ", states.GroupBy(row => row.Item2)
                .Select(group => $"{group.Key} {group.Count()}"));
            result.Text = $"{command} · {summary}";
            if (displayed.SequenceEqual(states)) return;
            displayed = states;
            resultRows.Children.Clear();
            foreach (var (name, status, ink) in states)
                resultRows.Children.Add(DesktopTheme.Row(8, theme.Text(name, 14, bold: true), theme.Text(status, 14, ink)));
        }

        async Task Send(StationLocks choice)
        {
            if (target.SelectedIndex < 0 || api?.Token is null) return;
            var current = desks.ToDictionary(desk => desk.Id);
            sentTo = targets[target.SelectedIndex].Desks;
            expected = choice;
            issuedAt = DateTimeOffset.UtcNow;
            skipped.Clear();
            foreach (var desk in sentTo)
            {
                var currentDesk = current.GetValueOrDefault(desk.Id);
                if (choice == StationLocks.None)
                {
                    deskLocks.Remove(desk.Id);
                    timedDeskLocks.Remove(desk.Id);
                }
                else if (currentDesk is { Online: true, LockControls: true } || deskLocks.ContainsKey(desk.Id) ||
                    timedDeskLocks.ContainsKey(desk.Id))
                {
                    var minutes = minuteChoices[Math.Max(0, duration.SelectedIndex)];
                    if (minutes == 0)
                    {
                        timedDeskLocks.Remove(desk.Id);
                        deskLocks[desk.Id] = choice;
                    }
                    else timedDeskLocks[desk.Id] = new DeskLock(desk.Id, choice, issuedAt.AddMinutes(minutes),
                        deskLocks.GetValueOrDefault(desk.Id));
                }
                else skipped[desk.Id] = currentDesk?.Online == true
                    ? ("รุ่นนี้ยังไม่รองรับ", theme.Warn) : ("ออฟไลน์ตอนส่ง", theme.Muted);
            }
            resultCard.IsVisible = true;
            ShowResults();
            updates.Start();
            await Refresh();
            if (dialog.IsVisible) ShowResults();
        }

        target.SelectionChanged += (_, _) => ShowSelection();
        ShowSelection();
        apply.Click += async (_, _) => await Send(
            (screen.IsChecked == true ? StationLocks.Screen : StationLocks.None) |
            (mouse.IsChecked == true ? StationLocks.Mouse : StationLocks.None) |
            (keyboard.IsChecked == true ? StationLocks.Keyboard : StationLocks.None));
        unlock.Click += async (_, _) =>
        {
            await Send(StationLocks.None);
            if (dialog.IsVisible) ShowSelection();
        };
        updates.Tick += (_, _) => ShowResults();
        close.Click += (_, _) => dialog.Close();
        try { await dialog.ShowDialog(this); }
        finally { updates.Stop(); }
    }

    private static string LockCaption(StationLocks locks)
    {
        if (locks.HasFlag(StationLocks.Screen)) return "ล็อกหน้าจอ";
        if (locks == (StationLocks.Mouse | StationLocks.Keyboard)) return "ล็อกเมาส์และคีย์บอร์ด";
        return locks == StationLocks.Mouse ? "ล็อกเมาส์" : "ล็อกคีย์บอร์ด";
    }

    private void OpenScreen(Desk desk)
    {
        if (closing || api?.Token is null || webEnvironment is null) return;
        if (viewer?.DeviceId == desk.Id)
        {
            if (viewer.WindowState == WindowState.Minimized) viewer.WindowState = WindowState.Normal;
            viewer.Activate();
            return;
        }
        var previous = viewer;
        var screen = new ScreenWindow(desk, api.Origin, certificatePin, webEnvironment, theme, api, audio);
        viewer = screen;
        previous?.Close();
        screen.RequestChanged += ViewerChanged;
        screen.InputRequested += SendInput;
        screen.PasteRequested += PasteFromClipboard;
        screen.Closed += (_, _) =>
        {
            if (!ReferenceEquals(viewer, screen)) return;
            viewer = null;
            ViewerChanged();
        };
        screen.Show();
        ViewerChanged();
    }

    private void ViewerChanged()
    {
        viewerRevision++;
        _ = Refresh();
    }

    private async void OnNotice(object? sender, RoutedEventArgs e)
    {
        if (api is not { Token: not null } service || desks.FirstOrDefault(desk => desk.Id == chatDevice) is not { Online: true } row ||
            string.IsNullOrWhiteSpace(NoticeText.Text) || sendingChat) return;
        var message = NoticeText.Text.Trim();
        var credential = service.Token;
        sendingChat = true;
        UpdateChatDisplay();
        try
        {
            await service.Post($"api/teacher/notice/{row.Id}", new Notice(message), lifetime.Token);
            if (!closing && service.Token == credential)
            {
                if (chatDrafts.TryGetValue(row.Id, out var draft) && draft.Trim() == message) chatDrafts.Remove(row.Id);
                if (chatDevice == row.Id)
                {
                    if (NoticeText.Text?.Trim() == message) NoticeText.Text = "";
                    chatNeedsJump = true;
                }
                await RefreshChat(service);
            }
        }
        catch (Exception error) { ShowFeedback(Friendly(error)); }
        finally { sendingChat = false; UpdateChatDisplay(); }
    }

    private async Task SignOut()
    {
        if (api?.Token is null) return;
        try { await api.Post("api/teacher/plan", new ViewPlan([], null, false, false), lifetime.Token); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
        ClearSession();
    }

    private void ClearSession()
    {
        audio?.StopCurrent();
        if (api is not null) api.Token = null;
        timer.Stop();
        publisher?.Stop();
        StopBroadcastFallback();
        ResetBroadcast();
        broadcastLine = null;
        onlineCount = null;
        deskLocks.Clear();
        timedDeskLocks.Clear();
        viewerRevision++;
        viewer?.Close();
        lastFeeds.Clear();
        playerBridge?.SetFeeds([]);
        desks = [];
        DeskList.ItemsSource = null;
        RefreshDeskList();
        ClearChatSession();
        History.ItemsSource = null;
        StopHistory();
        WindowFeedback.Clear(this);
        SetSignedIn(false);
    }

    private void Stop()
    {
        closing = true;
        ClearRoomWorkflow();
        StopHistory();
        StopBroadcastFallback();
        lifetime.Cancel();
        timer.Stop();
        managementPage?.Dispose();
        viewer?.Close();
        audio?.Dispose();
        publisher?.Dispose();
        localServer?.Dispose();
        api?.Dispose();
    }

    private static string Friendly(Exception error) =>
        error is HttpRequestException { StatusCode: HttpStatusCode.Conflict } ? "มีเครื่องผู้ดูแลอีกเครื่องกำลังจัดการห้อง" :
        error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } ? "ตรวจสอบบัญชีหรือรหัสผ่าน" :
        error is HttpRequestException or TaskCanceledException ? "ติดต่อระบบกลางไม่ได้หรือคำสั่งถูกปฏิเสธ" : error.Message;
}
