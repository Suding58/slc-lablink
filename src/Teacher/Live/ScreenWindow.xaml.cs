using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Classroom.Client;
using Classroom.Desktop;
using Microsoft.Web.WebView2.Core;

namespace Classroom.Teacher;

public partial class ScreenWindow : Window
{
    private readonly Uri origin;
    private readonly string? certificatePin;
    private readonly CoreWebView2Environment webEnvironment;
    private readonly DesktopTheme theme;
    private readonly ClassroomApi? audioApi;
    private readonly StationAudioPlayback? audio;
    private readonly Border audioPanel = new();
    private readonly DispatcherTimer controlRecovery = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer volumeTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private Button? listenButton;
    private TextBlock? audioStatus;
    private TextBlock? levelText;
    private Slider? volumeSlider;
    private Control? volumeActions;
    private bool supportsAudio;
    private bool sendingAudio;
    private bool sendingVolume;
    private bool synchronizingVolume;
    private int? shownVolume;
    private int? pendingVolume;
    private long lastVolumeAdjustment;
    private int? reportedVolume;
    private string volumeMessage = "";
    private PlayerBridge? bridge;
    private Feed? feed;
    private bool online;
    private bool connected = true;
    private bool stationLocked;
    private bool desktopUnavailable;
    private bool live;
    private bool fallbackLive;
    private bool frameStale;
    private bool closed;
    private string? playerError;
    private string? captureError;
    private bool fullscreen;
    private WindowState previousState;
    private readonly NativePlayer Player = new();
    private readonly RadioButton ViewOnly = Mode("ดูอย่างเดียว", "eye");
    private readonly RadioButton ControlMode = Mode("ควบคุมเครื่อง", "cursor");
    private readonly ComboBoxItem ActualPixels = new() { Content = "ขนาดจริง 100%", IsEnabled = false };
    private readonly ComboBox Sizing;
    private readonly TextBlock stationName;
    private readonly TextBlock studentName;
    private readonly ContentControl stationMark = new();
    private readonly CompactStatusStrip strip;
    private readonly Border toolbar = new();
    private readonly Border initialShade = new();
    private readonly TextBlock initialTitle = new();
    private readonly TextBlock initialDetail = new();
    private Button stopControl = null!;
    private Button paste = null!;
    private bool supportsClipboard;
    private string? clipboardFeedback;
    private CoreWebView2? playerWeb;
    private string resolution = "";
    private string transport = "";
    private int? fps;
    private int? roundTripMs;
    private int? bufferMs;

    public string DeviceId { get; }
    public bool IsStreaming => !closed && IsVisible && WindowState != WindowState.Minimized;
    public bool ControlRequested => ControlMode.IsChecked == true;
    public bool NativeResolution => ActualPixels.IsEnabled && Sizing.SelectedIndex == 1;
    internal bool CanSendInput { get; private set; }
    internal bool CanPaste => CanSendInput && supportsClipboard;
    private Desk? currentDesk;
    internal bool CanReceiveFile(long bytes) => currentDesk?.CanReceiveFile(bytes) == true;
    internal int InputRevision { get; private set; }

    internal event Action? RequestChanged;
    internal event Action<ScreenWindow, InputAction>? InputRequested;
    internal event Action<ScreenWindow>? PasteRequested;

    internal ScreenWindow(Desk desk, Uri origin, string? certificatePin, CoreWebView2Environment webEnvironment, DesktopTheme theme,
        ClassroomApi? audioApi = null, StationAudioPlayback? audio = null)
    {
        DeviceId = desk.Id;
        this.origin = origin;
        this.certificatePin = certificatePin;
        this.webEnvironment = webEnvironment;
        this.theme = theme;
        this.audioApi = audioApi;
        this.audio = audio;
        audioPanel.IsVisible = audioApi is not null;
        Width = 1060;
        Height = 730;
        MinWidth = 620;
        MinHeight = 370;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = DesktopTheme.WindowIcon();
        theme.Apply(this);
        ViewOnly.IsChecked = true;
        ControlMode.IsEnabled = false;
        Sizing = new ComboBox { Width = 160, Height = 40, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(Sizing, "ขนาดภาพ");
        Sizing.Items.Add("พอดีหน้าต่าง");
        Sizing.Items.Add(ActualPixels);
        Sizing.SelectedIndex = 0;
        stationName = theme.Text("", 16, bold: true);
        stationName.TextWrapping = TextWrapping.NoWrap;
        stationName.TextTrimming = TextTrimming.CharacterEllipsis;
        studentName = theme.Text("", 13, theme.Muted);
        studentName.TextWrapping = TextWrapping.NoWrap;
        studentName.TextTrimming = TextTrimming.CharacterEllipsis;
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto") };
        layout.Background = DesktopTheme.Paint(DesktopTheme.Navy);
        strip = new CompactStatusStrip(theme);
        var stage = new Grid();
        stage.Children.Add(initialShade);
        stage.Children.Add(Player);
        DesktopTheme.Put(layout, toolbar, 0);
        DesktopTheme.Put(layout, audioPanel, 0, 1);
        DesktopTheme.Put(layout, stage, 0, 2);
        DesktopTheme.Put(layout, strip, 0, 3);
        Content = layout;
        Player.SetPresentationVisible(false);
        RefreshAppearance();
        ViewOnly.IsCheckedChanged += OnModeChanged;
        ControlMode.IsCheckedChanged += OnModeChanged;
        Sizing.SelectionChanged += OnSizingChanged;
        volumeTimer.Tick += (_, _) =>
        {
            volumeTimer.Stop();
            _ = ApplyPendingVolume();
        };
        controlRecovery.Tick += (_, _) =>
        {
            controlRecovery.Stop();
            if (!live && !fallbackLive && ControlRequested) ViewOnly.IsChecked = true;
        };
        if (audio is not null) audio.Changed += UpdateAudio;
        KeyDown += OnKeyDown;
        Opened += OnLoaded;
        Closed += OnClosed;
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty) OnStateChanged(WindowState); };
        UpdateDesk(desk);
    }

    internal void RefreshAppearance()
    {
        theme.Apply(this);
        strip.ApplyTheme(theme);
        Player.SetBackground(System.Drawing.ColorTranslator.FromHtml(theme.Dark ? "#0D1728" : "#172338"));
        if (playerWeb is not null)
            playerWeb.Profile.PreferredColorScheme = theme.Dark ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
        foreach (var child in new Control[] { ViewOnly, ControlMode, Sizing, stationMark, stationName, studentName, initialTitle, initialDetail })
            if (child.Parent is Panel panel) panel.Children.Remove(child);
        studentName.Foreground = DesktopTheme.Paint(theme.Muted);
        stationName.Foreground = DesktopTheme.Paint(theme.Ink);
        toolbar.Background = DesktopTheme.Paint(theme.Surface);
        toolbar.Padding = new Thickness(13, 8);
        toolbar.BorderThickness = new Thickness(0, 0, 0, 1);
        var identity = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 7 };
        DesktopTheme.Put(identity, stationMark, 0);
        DesktopTheme.Put(identity, DesktopTheme.Column(1, stationName, studentName), 1);
        var modes = DesktopTheme.Box(theme.Soft, DesktopTheme.Row(3, ViewOnly, ControlMode), 12, new Thickness(3, 1), theme.Line);
        modes.HorizontalAlignment = HorizontalAlignment.Left;
        var fullScreenButton = theme.Action("เต็มจอ", "full-screen");
        ToolTip.SetTip(fullScreenButton, "เต็มจอ · F11");
        fullScreenButton.Click += OnFullScreen;
        stopControl = theme.Action("หยุดควบคุม", "close-circle");
        stopControl.Content = DesktopTheme.Row(6, DesktopTheme.Icon("close-circle", theme.Warn, 17),
            theme.Text("หยุดควบคุม", 14, theme.Warn, bold: true));
        stopControl.Background = DesktopTheme.Paint(theme.Dark ? "#4D3823" : "#FFF0D9");
        stopControl.BorderBrush = DesktopTheme.Paint(theme.Warn);
        stopControl.Click += (_, _) => ViewOnly.IsChecked = true;
        paste = theme.Action("วางจากเครื่องนี้", "clipboard");
        paste.Content = DesktopTheme.Icon("clipboard", theme.Accent, 19);
        paste.Width = 40;
        paste.Padding = new Thickness(0);
        AutomationProperties.SetName(paste, "วางจากเครื่องนี้");
        paste.Click += (_, _) => PasteRequested?.Invoke(this);
        ToolTip.SetTip(paste, "วางข้อความหรือส่งไฟล์ที่คัดลอก · Ctrl+V");
        var actions = DesktopTheme.Row(7, paste, stopControl, Sizing, fullScreenButton);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnSpacing = 9, RowSpacing = 6 };
        DesktopTheme.Put(heading, identity, 0);
        DesktopTheme.Put(heading, modes, 1);
        DesktopTheme.Put(heading, actions, 2);
        heading.SizeChanged += (_, args) =>
        {
            var stack = args.NewSize.Width < 805;
            Grid.SetColumn(modes, 1);
            Grid.SetColumnSpan(modes, stack ? 2 : 1);
            modes.HorizontalAlignment = stack ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            Grid.SetColumn(actions, stack ? 0 : 2);
            Grid.SetColumnSpan(actions, stack ? 3 : 1);
            Grid.SetRow(actions, stack ? 1 : 0);
        };
        toolbar.Child = heading;
        BuildAudioPanel();
        initialTitle.Foreground = DesktopTheme.Paint("#EEF5FF");
        initialTitle.FontSize = 24;
        initialTitle.FontWeight = FontWeight.SemiBold;
        initialTitle.HorizontalAlignment = HorizontalAlignment.Center;
        initialDetail.Foreground = DesktopTheme.Paint("#BFCDE3");
        initialDetail.TextWrapping = TextWrapping.Wrap;
        initialDetail.MaxWidth = 590;
        initialDetail.TextAlignment = TextAlignment.Center;
        var waitIcon = DesktopTheme.Box("#493724", DesktopTheme.Icon("clock-circle", "#FFD497", 30), 12, new Thickness(12));
        waitIcon.HorizontalAlignment = HorizontalAlignment.Center;
        var waiting = DesktopTheme.Column(8, waitIcon, initialTitle, initialDetail);
        waiting.HorizontalAlignment = HorizontalAlignment.Center;
        waiting.VerticalAlignment = VerticalAlignment.Center;
        initialShade.Background = DesktopTheme.Paint(theme.Dark ? "#0D1728" : "#172338");
        initialShade.Child = waiting;
        UpdateStatus();
    }

    private async void OnLoaded(object? sender, EventArgs e)
    {
        if (bridge is not null) return;
        if (this.TryGetPlatformHandle() is { } platform)
            WindowsTaskbar.RestoreTitleIcon(platform.Handle);
        try
        {
            var web = await Player.Initialize(webEnvironment);
            if (closed) return;
            playerWeb = web;
            web.Profile.PreferredColorScheme = theme.Dark ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
            bridge = new PlayerBridge(web, origin, certificatePin, expanded: true);
            bridge.MessageReceived += OnPlayerMessage;
            UpdatePlayer();
            UpdateStatus();
            Player.SetPresentationVisible(true);
        }
        catch (Exception error)
        {
            if (!closed)
            {
                playerError = error.Message;
                UpdateStatus();
            }
        }
    }

    internal void UpdateDesk(Desk? desk)
    {
        var name = desk?.Name ?? DeviceId.ToUpperInvariant();
        stationName.Text = name;
        studentName.Text = desk?.StudentLabel() ?? "ยังไม่ระบุผู้ใช้";
        Title = ProductIdentity.WindowTitle($"จอ {name}", typeof(ScreenWindow).Assembly);
        var wasOnline = online;
        online = desk?.Online == true;
        supportsAudio = desk is { Online: true, Management: true };
        supportsClipboard = desk is { Online: true, ClipboardTools: true };
        currentDesk = desk;
        reportedVolume = desk?.OutputVolume;
        ReadVolumeLevel();
        stationLocked = desk is { AppliedLocks: not StationLocks.None };
        desktopUnavailable = desk?.DesktopUnavailable == true;
        captureError = online ? desk?.VideoError : null;
        if (stationMark.Content is null || wasOnline != online) stationMark.Content = DesktopTheme.DeviceMark(online);
        if ((!online || stationLocked || desktopUnavailable) && ControlRequested) ViewOnly.IsChecked = true;
        if (!supportsAudio) audio?.Stop(this);
        if (desk?.Online == true)
        {
            if (!desk.ExtendedViewer && Sizing.SelectedIndex == 1) Sizing.SelectedIndex = 0;
            ActualPixels.IsEnabled = desk.ExtendedViewer;
            ToolTip.SetTip(ActualPixels, desk.ExtendedViewer ? null : "อัปเดตโปรแกรมบนเครื่องผู้ใช้เพื่อใช้ขนาดจริง");
        }
        UpdateStatus();
        UpdateAudio();
    }

    internal void SetConnection(bool connected)
    {
        if (closed || this.connected == connected) return;
        this.connected = connected;
        if (!connected)
        {
            ViewOnly.IsChecked = true;
            audio?.Stop(this);
        }
        UpdateStatus();
        UpdateAudio();
    }

    internal void SetFeed(Feed? next)
    {
        if (closed) return;
        feed = next is { Control: true } && !ControlRequested ? next with { Control = false } : next;
        if (feed is null)
        {
            live = false;
            fallbackLive = false;
            frameStale = false;
            resolution = "";
            transport = "";
            fps = roundTripMs = null;
            if (ControlRequested) ViewOnly.IsChecked = true;
        }
        UpdatePlayer();
        UpdateStatus();
    }

    private void UpdatePlayer() =>
        bridge?.SetFeeds(feed is { } current && IsStreaming ? [current] : [], NativeResolution);

    private void UpdateStatus()
    {
        var hasImage = (live || fallbackLive) && connected && online && !desktopUnavailable;
        var controlling = IsStreaming && hasImage && !stationLocked && feed?.Control == true && ControlRequested;
        if (CanSendInput && !controlling) InputRevision++;
        CanSendInput = controlling;
        var (title, detail, tone) = playerError is not null ? ("เปิดตัวเล่นภาพสดไม่สำเร็จ", playerError, "error") :
            !connected ? ("กำลังเชื่อมต่อเซิร์ฟเวอร์ใหม่", "ระบบจะลองเชื่อมต่อภาพอีกครั้งเมื่อเซิร์ฟเวอร์พร้อม", "waiting") :
            !online ? ("เครื่องผู้ใช้ออฟไลน์", $"{DeviceId.ToUpperInvariant()} ยังไม่เชื่อมต่อกับเซิร์ฟเวอร์", "offline") :
            desktopUnavailable ? ("Windows พักภาพและการควบคุม", "ตรวจหน้าจอที่เครื่องผู้ใช้ เช่น หน้าต่าง UAC หรือหน้าล็อก Windows", "waiting") :
            frameStale ? ("ออนไลน์ · ภาพหยุดอัปเดต", captureError ?? "เคยได้รับภาพแล้ว ระบบกำลังลองเชื่อมต่อภาพใหม่", "waiting") :
            ("ออนไลน์ · กำลังรอภาพ", captureError ?? $"เชื่อมต่อกับ {DeviceId.ToUpperInvariant()} แล้ว ระบบกำลังรอภาพจากเครื่อง", "waiting");
        initialTitle.Text = title;
        initialDetail.Text = detail;
        initialShade.IsVisible = bridge is null && !hasImage;
        bridge?.SetViewerStatus(title, detail, tone);
        ControlMode.IsEnabled = hasImage && !stationLocked;
        ToolTip.SetTip(ControlMode, stationLocked ? "ปลดล็อกเครื่องก่อนควบคุม" : hasImage ? null : "รอให้ภาพพร้อมก่อนควบคุม");
        if (stopControl is not null) stopControl.IsVisible = ControlRequested;
        if (paste is not null)
        {
            paste.IsVisible = ControlRequested;
            paste.IsEnabled = CanPaste;
            ToolTip.SetTip(paste, supportsClipboard ? "วางข้อความหรือส่งไฟล์ที่คัดลอก · Ctrl+V" :
                "อัปเดตโปรแกรมบนเครื่องผู้ใช้เพื่อใช้คลิปบอร์ด");
        }
        ControlMode.Classes.Set("control-active", ControlRequested);
        toolbar.BorderBrush = DesktopTheme.Paint(ControlRequested ? theme.Warn : theme.Line);
        var items = new List<StatusItem>
        {
            new(hasImage ? "monitor" : tone == "offline" ? "monitor-off" : "clock-circle",
                hasImage ? fallbackLive ? "ภาพสำรอง JPEG" : transport.Length == 0 ? "WebRTC" : $"WebRTC · {transport}" : title,
                hasImage && !fallbackLive ? StatusTone.Live : tone == "error" ? StatusTone.Error : StatusTone.Attention,
                Detail: fallbackLive && hasImage ? "กำลังแสดงภาพสำรองระหว่างเชื่อมต่อวิดีโอใหม่" : null),
            new(ControlRequested ? "cursor" : "eye", controlling ? "กำลังควบคุม" : ControlRequested ? "กำลังเปิดการควบคุม" : "ดูอย่างเดียว",
                ControlRequested ? StatusTone.Attention : StatusTone.Neutral)
        };
        if (resolution.Length > 0) items.Add(new("full-screen", resolution, OnRight: true));
        if (audio?.IsListening(this) == true)
            items.Add(new("volume-loud", "ฟังเสียงระบบ", StatusTone.Active, HideBelowWidth: 610));
        if (ControlRequested && clipboardFeedback is not null)
            items.Add(new("clipboard", clipboardFeedback, HideBelowWidth: 750));
        if (hasImage && live && fps is > 0)
            items.Add(new("monitor", $"{fps} FPS", OnRight: true, HideBelowWidth: 610));
        if (hasImage && live && roundTripMs is >= 0)
            items.Add(new("global", $"RTT {roundTripMs} ms", OnRight: true, HideBelowWidth: 690,
                Detail: "เวลารับส่งข้อมูลไป–กลับของการเชื่อมต่อ WebRTC"));
        if (hasImage && live && bufferMs is >= 0)
            items.Add(new("clock-circle", $"บัฟเฟอร์ {bufferMs} ms", OnRight: true, HideBelowWidth: 820,
                Detail: "เวลาเฉลี่ยที่เฟรมรอในบัฟเฟอร์ WebRTC ก่อนถอดรหัส ช่วงการวัดล่าสุด"));
        strip.Set(items.ToArray());
    }

    private void OnPlayerMessage(PlayerMessage message)
    {
        if (message.Kind == "shortcut")
        {
            if (message.State == "F11" || (message.State == "Escape" && fullscreen)) ToggleFullScreen();
            return;
        }
        if (message.Id != DeviceId || feed is null || !IsStreaming) return;
        if (message.Kind == "state")
        {
            var previousLive = live;
            var previousFallback = fallbackLive;
            live = message.State == "live";
            fallbackLive = message.State == "fallback";
            frameStale = message.State == "stale";
            if (previousLive != live || previousFallback != fallbackLive) resolution = "";
            if (!live)
            {
                transport = "";
                fps = roundTripMs = bufferMs = null;
            }
            if (live || fallbackLive) controlRecovery.Stop();
            else if (ControlRequested && !controlRecovery.IsEnabled) controlRecovery.Start();
            UpdateStatus();
        }
        else if (message.Kind == "resolution" && message.Width > 0 && message.Height > 0)
        {
            resolution = $"{message.Width} × {message.Height}";
            UpdateStatus();
        }
        else if (message.Kind == "stats" && live)
        {
            transport = message.Transport switch { "udp" => "UDP", "tcp" => "TCP", _ => "" };
            fps = message.Fps;
            roundTripMs = message.RoundTripMs;
            bufferMs = message.BufferMs;
            UpdateStatus();
        }
        else if (message.Kind == "input" && CanSendInput && message.Input is { } input)
            InputRequested?.Invoke(this, input);
        else if (message.Kind == "paste" && CanPaste)
            PasteRequested?.Invoke(this);
    }

    internal void SetClipboardFeedback(string? text)
    {
        if (closed) return;
        clipboardFeedback = text;
        UpdateStatus();
    }

    private void OnModeChanged(object? sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (!ControlRequested) controlRecovery.Stop();
        if (!ControlRequested && feed is { Control: true } current) SetFeed(current with { Control = false });
        UpdateStatus();
        RequestChanged?.Invoke();
    }

    private void OnSizingChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdatePlayer();
        RequestChanged?.Invoke();
    }

    private void OnStateChanged(WindowState state)
    {
        if (!IsLoaded) return;
        if (state == WindowState.Minimized)
        {
            SetFeed(null);
            ViewOnly.IsChecked = true;
            audio?.Stop(this);
        }
        RequestChanged?.Invoke();
    }

    private void OnFullScreen(object? sender, RoutedEventArgs e) => ToggleFullScreen();

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (CanPaste && e.Key == Key.V && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            PasteRequested?.Invoke(this);
            return;
        }
        if (e.Key != Key.F11 && !(e.Key == Key.Escape && fullscreen)) return;
        ToggleFullScreen();
        e.Handled = true;
    }

    private void ToggleFullScreen()
    {
        if (!fullscreen) previousState = WindowState;
        fullscreen = !fullscreen;
        toolbar.IsVisible = strip.IsVisible = !fullscreen;
        WindowState = fullscreen ? WindowState.FullScreen : previousState;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        closed = true;
        controlRecovery.Stop();
        volumeTimer.Stop();
        pendingVolume = null;
        if (audio is not null)
        {
            audio.Changed -= UpdateAudio;
            audio.Stop(this);
        }
    }

    private void BuildAudioPanel()
    {
        var volume = new Slider { Minimum = 0, Maximum = 100, Value = shownVolume ?? 50, Width = 132,
            VerticalAlignment = VerticalAlignment.Center, SmallChange = 1, LargeChange = 10 };
        volumeSlider = volume;
        AutomationProperties.SetName(volume, "ระดับเสียงเครื่องผู้ใช้");
        levelText = theme.Text(VolumeLabel(), 13, theme.Muted);
        levelText.MinWidth = 35;
        volume.PropertyChanged += (_, e) =>
        {
            if (e.Property != Slider.ValueProperty || synchronizingVolume || !AudioAvailable) return;
            var value = (int)Math.Round(volume.Value);
            if (shownVolume == value) return;
            shownVolume = pendingVolume = value;
            lastVolumeAdjustment = System.Diagnostics.Stopwatch.GetTimestamp();
            if (volumeMessage == "ส่งคำสั่งปรับเสียงไม่สำเร็จ") volumeMessage = "";
            levelText.Text = VolumeLabel();
            if (!volumeTimer.IsEnabled && !sendingVolume) volumeTimer.Start();
        };
        volume.AddHandler(PointerReleasedEvent, (_, _) =>
        {
            volumeTimer.Stop();
            _ = ApplyPendingVolume();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        var unmute = theme.Action("เปิดเสียง", "volume-loud");
        var mute = theme.Action("ปิดเสียง", "volume-cross");
        unmute.Click += async (_, _) => await SendAudioAction(DeviceAction.SetMute, 0);
        mute.Click += async (_, _) => await SendAudioAction(DeviceAction.SetMute, 1);
        volumeActions = new WrapPanel { ItemSpacing = 6, LineSpacing = 4 };
        ((WrapPanel)volumeActions).Children.AddRange([unmute, mute, DesktopTheme.Row(6, volume, levelText)]);
        listenButton = theme.Action("ฟังเสียง", "volume-loud");
        listenButton.Click += (_, _) =>
        {
            if (audio is null || !supportsAudio || !connected) return;
            if (audio.IsListening(this)) audio.Stop(this);
            else audio.Start(this, DeviceId, stationName.Text ?? DeviceId.ToUpperInvariant());
        };
        var fields = new WrapPanel { ItemSpacing = 8, LineSpacing = 5 };
        fields.Children.AddRange([volumeActions, listenButton]);
        audioStatus = theme.Text("", 12, theme.Muted);
        audioStatus.TextWrapping = TextWrapping.Wrap;
        audioPanel.Background = DesktopTheme.Paint(theme.Soft);
        audioPanel.BorderBrush = DesktopTheme.Paint(theme.Line);
        audioPanel.BorderThickness = new Thickness(0, 0, 0, 1);
        audioPanel.Padding = new Thickness(13, 6);
        audioPanel.Child = DesktopTheme.Column(3, fields, audioStatus);
        UpdateAudio();
    }

    private void UpdateAudio()
    {
        if (closed || audioStatus is null || listenButton is null || volumeActions is null) return;
        var available = AudioAvailable;
        var listening = audio?.IsListening(this) == true;
        volumeActions.IsEnabled = available;
        listenButton.IsEnabled = available && audio is not null;
        var label = listening ? "หยุดฟัง" : "ฟังเสียง";
        if (AutomationProperties.GetName(listenButton) != label)
        {
            listenButton.Content = DesktopTheme.Row(6, DesktopTheme.Icon(listening ? "close-circle" : "volume-loud", theme.Accent, 17),
                theme.Text(label, 14, bold: true));
            AutomationProperties.SetName(listenButton, label);
        }
        var message = audio?.Message(this);
        audioStatus.Text = !available ? "รอเครื่องผู้ใช้ออนไลน์และรองรับคำสั่งเสียง" :
            string.Join(" · ", new[] { message, volumeMessage }.Where(item => !string.IsNullOrEmpty(item)));
        audioStatus.IsVisible = !string.IsNullOrEmpty(audioStatus.Text);
        UpdateStatus();
    }

    private bool AudioAvailable => !closed && connected && supportsAudio && audioApi?.Token is not null;

    private string VolumeLabel() => shownVolume is { } level ? $"{level}%" : "—";

    private void ReadVolumeLevel()
    {
        if (reportedVolume is not { } actual || pendingVolume is not null || sendingVolume) return;
        if (lastVolumeAdjustment != 0 && actual != shownVolume &&
            System.Diagnostics.Stopwatch.GetElapsedTime(lastVolumeAdjustment) < TimeSpan.FromSeconds(4)) return;
        lastVolumeAdjustment = 0;
        if (shownVolume == actual) return;
        shownVolume = actual;
        synchronizingVolume = true;
        try
        {
            if (volumeSlider is not null) volumeSlider.Value = actual;
            if (levelText is not null) levelText.Text = VolumeLabel();
        }
        finally { synchronizingVolume = false; }
    }

    private async Task ApplyPendingVolume()
    {
        if (sendingVolume || pendingVolume is not { } level) return;
        pendingVolume = null;
        if (!AudioAvailable) return;
        sendingVolume = true;
        try
        {
            await audioApi!.Post("api/teacher/tools/action", new ActionRequest([DeviceId], DeviceAction.SetVolume, Value: level));
        }
        catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            volumeMessage = "ส่งคำสั่งปรับเสียงไม่สำเร็จ";
            lastVolumeAdjustment = 0;
        }
        finally
        {
            sendingVolume = false;
            if (!closed && pendingVolume is not null) volumeTimer.Start();
            UpdateAudio();
        }
    }

    private async Task SendAudioAction(DeviceAction action, int value)
    {
        if (sendingAudio || !connected || !supportsAudio || audioApi?.Token is null) return;
        sendingAudio = true;
        UpdateAudio();
        try
        {
            await audioApi.Post("api/teacher/tools/action", new ActionRequest([DeviceId], action, Value: value));
            volumeMessage = value == 0 ? "ส่งคำสั่งเปิดเสียงแล้ว" : "ส่งคำสั่งปิดเสียงแล้ว";
        }
        catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            volumeMessage = "ส่งคำสั่งเสียงไม่สำเร็จ";
        }
        finally
        {
            sendingAudio = false;
            UpdateAudio();
        }
    }

    private static RadioButton Mode(string label, string icon)
    {
        var button = new RadioButton { GroupName = "Mode", Content = DesktopTheme.Row(6,
            new SolarGlyph { Glyph = icon }, new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }) };
        button.Classes.Add("viewer-mode");
        AutomationProperties.SetName(button, label);
        return button;
    }

}
