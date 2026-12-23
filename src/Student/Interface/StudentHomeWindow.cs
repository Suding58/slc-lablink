using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Classroom.Client;
using Classroom.Desktop;
using static Classroom.Desktop.DesktopTheme;
using Button = Avalonia.Controls.Button;
using Control = Avalonia.Controls.Control;
using HorizontalAlignment = Avalonia.Layout.HorizontalAlignment;
using Panel = Avalonia.Controls.Panel;
using VerticalAlignment = Avalonia.Layout.VerticalAlignment;
using TextBox = Avalonia.Controls.TextBox;
using ListBox = Avalonia.Controls.ListBox;

namespace Classroom.Student;

internal sealed class StudentHomeWindow : Window
{
    private AgentConfig config;
    private readonly DesktopTheme theme = new();
    private readonly CompactStatusStrip strip;
    private readonly LanTrafficMeter lanTraffic = new();
    private readonly ListBox chat = new();
    private readonly TextBox message;
    private readonly TextBlock identity = new();
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly List<string> messages = [];
    private Button logout = null!;
    private Control emptyChat = null!;
    private StudentEntryWindow? entry;
    private StudentWindow? runtime;
    private StudentSettingsWindow? settings;
    private string? reportedRoom;
    private string? administratorStationName;
    private bool closingForRoom;
    private bool openingSettings;
    private EntryState state = EntryState.Waiting;
    private bool sending;

    public StudentHomeWindow(AgentConfig config)
    {
        this.config = config;
        UpdateTitle();
        Width = 650;
        Height = 550;
        MinWidth = 495;
        MinHeight = 530;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = WindowIcon();
        strip = new CompactStatusStrip(theme);
        message = theme.Input("ข้อความถึงผู้ดูแล", "พิมพ์ข้อความถึงผู้ดูแล");
        message.MaxLength = 240;
        feedback.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBlock.TextProperty) feedback.IsVisible = !string.IsNullOrWhiteSpace(feedback.Text);
        };
        message.KeyDown += (_, e) => { if (e.Key == Key.Enter) { _ = Send(message.Text ?? ""); e.Handled = true; } };
        Opened += (_, _) =>
        {
            if (this.TryGetPlatformHandle() is { } platform)
                WindowsTaskbar.SetWindow(platform.Handle, "Student", ProductIdentity.StudentDisplayName,
                    Environment.GetCommandLineArgs().Skip(1).FirstOrDefault());
        };
        Closing += (_, args) =>
        {
            if (closingForRoom || args.CloseReason != WindowCloseReason.WindowClosing) return;
            args.Cancel = true;
            if (!args.IsProgrammatic && StudentApp.Probe is null) Program.Journal.Write("window_hidden_by_user");
            Hide();
        };
        Render();
        ApplyStatus("กำลังเชื่อมต่อ LAN", StatusTone.Attention, EntryState.Waiting, null, false);
    }

    public void Connect(StudentWindow owner) => Dispatcher.UIThread.Post(() => runtime = owner);

    internal void ShowSettings() => Dispatcher.UIThread.Post(OpenSettings);

    private async void OpenSettings()
    {
        if (settings is not null) { settings.Activate(); return; }
        if (openingSettings || runtime is not { } agent || closingForRoom) return;
        openingSettings = true;
        try
        {
            if (!await agent.CanOpenSettings() || runtime != agent || closingForRoom) return;
            if (state == EntryState.Waiting) ShowEntry(true);
            else if (!IsVisible) Show();
            var owner = (Window?)entry ?? this;
            if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal;
            var dialog = new StudentSettingsWindow(theme, config, reportedRoom, agent.RequestSettings, administratorStationName)
                { Topmost = owner.Topmost };
            settings = dialog;
            await dialog.ShowDialog(owner);
        }
        finally { settings = null; openingSettings = false; }
    }

    internal void CloseForRoomChange()
    {
        closingForRoom = true;
        CloseEntry();
        Close();
    }

    internal void UpdatePreferences(AgentConfig updated) => Dispatcher.UIThread.Post(() =>
    {
        config = updated;
        UpdateTitle();
    });

    private string DeviceLabel()
    {
        var id = config.DeviceId!.ToUpperInvariant();
        var name = administratorStationName ?? config.StationName;
        return name is null || name.Equals(id, StringComparison.OrdinalIgnoreCase) ? id : $"{id} · {name}";
    }

    private void UpdateTitle() => Title = ProductIdentity.WindowTitle(DeviceLabel(), typeof(StudentHomeWindow).Assembly);

    public void ShowHome() => Dispatcher.UIThread.Post(() =>
    {
        if (settings is not null) { settings.Activate(); return; }
        if (state == EntryState.Waiting)
        {
            entry?.BringForward(activate: true);
            return;
        }
        CloseEntry();
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        Activate();
    });

    private void Render()
    {
        theme.Apply(this);
        feedback.Foreground = Paint(theme.Warn);
        identity.Foreground = Paint(theme.Muted);
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var brand = Brand();
        brand.Width = 166;
        brand.Height = 42;
        Put(top, brand, 0);
        Put(top, theme.ThemeSwitch(ToggleTheme), 1);

        foreach (var control in new Avalonia.Controls.Control[] { chat, message, identity, feedback })
            if (control.Parent is Panel panel) panel.Children.Remove(control);
        var send = theme.Action("ส่ง", "chat-round-line", true);
        send.Height = InputHeight;
        send.Click += async (_, _) => await Send(message.Text ?? "");
        theme.InputIcon(message, "chat-round-line");
        var help = theme.Action("ขอความช่วยเหลือ", "bell");
        help.Click += async (_, _) =>
        {
            if (runtime is not { } agent) return;
            help.IsEnabled = false;
            try
            {
                var sent = await agent.RequestHelp();
                Report(sent ? "ส่งคำขอเข้าคิวแล้ว" : "ส่งคำขอไม่ได้ ตรวจการเชื่อมต่อ", warning: !sent);
            }
            finally { help.IsEnabled = true; }
        };
        var submit = theme.Action("ส่งไฟล์ให้ผู้ดูแล", "folder-with-files");
        submit.Click += async (_, _) =>
        {
            submit.IsEnabled = false;
            try { await SubmitFile(); }
            finally { submit.IsEnabled = true; }
        };
        logout = theme.Action("ออกจากระบบ", "logout-2");
        logout.Click += (_, _) => runtime?.RequestSignOut();
        logout.IsEnabled = state is EntryState.Student or EntryState.Guest;
        var card = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,Auto"), RowSpacing = 8 };
        Put(card, Row(9, Box(theme.Soft, DesktopTheme.Icon("chat-round-dots", theme.Accent),
            11, new Thickness(7)), theme.Text("แชทกับผู้ดูแล", 17, bold: true)), 0);
        var chatBody = new Grid();
        chat.ItemTemplate = new FuncDataTemplate<string>((text, _) =>
        {
            if (text is null) return null;
            const string myPrefix = "ฉัน · ", teacherPrefix = "ผู้ดูแล · ";
            bool mine = text.StartsWith(myPrefix, StringComparison.Ordinal);
            bool fromTeacher = text.StartsWith(teacherPrefix, StringComparison.Ordinal);
            var bubbleText = theme.Text(mine ? text[myPrefix.Length..] : fromTeacher ? text[teacherPrefix.Length..] : text, 14);
            var bubble = theme.GlassCard(Column(5,
                theme.Text(mine ? "ฉัน" : fromTeacher ? "ผู้ดูแล" : "สถานะ", 11, theme.Accent, bold: true), bubbleText),
                12, new Thickness(10, 5));
            bubble.HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            bubble.MaxWidth = 415;
            return bubble;
        });
        var emptyLabel = theme.Text("ยังไม่มีข้อความ", 14, theme.Muted);
        emptyLabel.HorizontalAlignment = HorizontalAlignment.Center;
        emptyChat = Column(6, DesktopTheme.Icon("chat-round-line", theme.Accent, 23), emptyLabel);
        emptyChat.VerticalAlignment = VerticalAlignment.Center;
        emptyChat.HorizontalAlignment = HorizontalAlignment.Center;
        emptyChat.IsHitTestVisible = false;
        emptyChat.IsVisible = messages.Count == 0;
        Put(chatBody, chat, 0);
        Put(chatBody, emptyChat, 0);
        Put(card, Box(theme.Soft, chatBody, 14, new Thickness(5), theme.Line), 0, 1);
        var compose = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Put(compose, message, 0);
        Put(compose, send, 1);
        Put(card, compose, 0, 2);
        Put(card, feedback, 0, 3);
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 5 };
        actions.Children.AddRange([help, submit, logout]);
        Put(card, actions, 0, 4);
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 11, Margin = new Thickness(18, 12) };
        Put(body, Column(6, theme.Text("ห้องเรียนคอมพิวเตอร์", 25, bold: true), identity), 0);
        Put(body, theme.GlassCard(card, 19, new Thickness(14)), 0, 1);
        Put(body, Column(4, theme.Text("เครื่องห้องเรียนนี้บันทึกชื่อแอปและเวลาเข้า–ออกบัญชี", 12, theme.Muted),
            theme.Text($"ผู้พัฒนา · {ProductIdentity.Developer}", 12, theme.Muted)), 0, 2);
        if (strip.Parent is Panel previous) previous.Children.Remove(strip);
        strip.ApplyTheme(theme);
        var frame = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Put(frame, Box(Navy, top, padding: new Thickness(17, 8)), 0);
        Put(frame, body, 0, 1);
        Put(frame, strip, 0, 2);
        Content = frame;
    }

    private async Task SubmitFile()
    {
        if (runtime is not { } agent) return;
        try
        {
            var round = (await agent.ActiveCollections()).FirstOrDefault();
            if (round is null) { Report("ยังไม่มีรอบรับไฟล์สำหรับเครื่องนี้"); return; }
            if (round.Submitted) { Report($"ส่งไฟล์ในรอบ «{round.Title}» แล้ว", warning: false); return; }
            var selected = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                { Title = $"เลือกไฟล์สำหรับรอบ {round.Title}", AllowMultiple = false });
            if (selected.Count != 1) return;
            await using var stream = await selected[0].OpenReadAsync();
            if (!stream.CanSeek || stream.Length is <= 0 or > ManagementLimits.MaxFileBytes ||
                !ManagementLimits.ValidFilename(selected[0].Name))
            { Report("เลือกไฟล์ขนาด 1 ไบต์ถึง 10 MiB และชื่อไฟล์ที่ Windows รองรับ"); return; }
            var result = await agent.SubmitCollection(round.Id, selected[0].Name, stream);
            Report(result is null ? "ส่งไฟล์ไม่สำเร็จ" : $"ส่ง {result.Name} ในรอบ «{round.Title}» แล้ว", warning: result is null);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException
            or UnauthorizedAccessException or InvalidDataException)
        { Report("ส่งไฟล์ไม่สำเร็จ ตรวจว่ารอบยังเปิดและเชื่อมต่อกับเครื่องผู้ดูแล"); }
    }

    private async Task Send(string value)
    {
        if (runtime is not { } agent || string.IsNullOrWhiteSpace(value) || sending) return;
        sending = true;
        try { if (await agent.RequestMessage(value) && value == message.Text) message.Text = ""; }
        finally { sending = false; }
    }

    public void UpdateStatus(string connection, StatusTone tone, EntryState login, string? student, bool pending,
        int? responseMilliseconds, string? room, string? administratorName) => Dispatcher.UIThread.Post(() =>
    {
        reportedRoom = room ?? reportedRoom;
        if (administratorStationName != administratorName)
        {
            administratorStationName = administratorName;
            UpdateTitle();
        }
        ApplyStatus(connection, tone, login, student, pending, responseMilliseconds);
    });

    private void ApplyStatus(string connection, StatusTone tone, EntryState login, string? student, bool pending, int? responseMilliseconds = null)
    {
        var signedInNow = state == EntryState.Waiting && login != EntryState.Waiting;
        if (state != login) settings?.Close();
        state = login;
        if (login == EntryState.Waiting)
        {
            if (IsVisible) Hide();
        }
        else CloseEntry();
        identity.Text = login switch
        {
            EntryState.Student => $"เลขประจำตัว {student}",
            EntryState.Guest => "เข้าใช้งานโดยไม่ระบุเลขประจำตัว",
            _ => "รอระบุเลขประจำตัว"
        };
        logout.IsEnabled = login is EntryState.Student or EntryState.Guest;
        var labels = new List<StatusItem>
        {
            new("global", connection, tone), new("notebook", config.DeviceId!.ToUpperInvariant(), Detail: DeviceLabel()),
            new("user-rounded", login switch
            {
                EntryState.Student => "ลงชื่อแล้ว", EntryState.Guest => "เข้าโดยไม่ระบุเลข", _ => "รอเลขประจำตัว"
            })
        };
        if (pending) labels.Add(new("history", "รอส่งประวัติ", StatusTone.Attention, OnRight: true));
        var lan = tone == StatusTone.Ready && login != EntryState.Waiting && IsVisible && WindowState != WindowState.Minimized &&
            Uri.TryCreate(config.Origin, UriKind.Absolute, out var configured) ? configured : null;
        if (responseMilliseconds is { } elapsed && tone == StatusTone.Ready)
            labels.Add(new("clock-circle", elapsed == 0 ? "<1 ms" : $"{elapsed} ms", OnRight: true,
                Detail: "เวลาตอบกลับของคำขอล่าสุดถึงเครื่องผู้ดูแล", HideBelowWidth: pending ? 570 : 0));
        if (lanTraffic.Read(lan) is { } traffic)
            labels.Add(traffic with { OnRight = true, HideBelowWidth = pending ? 710 : 610 });
        strip.Set(labels.ToArray());
        if (signedInNow && !IsVisible) Show();
    }

    public void AgentUnavailable(string error) => Dispatcher.UIThread.Post(() =>
    {
        ApplyStatus("เริ่มโปรแกรมไม่ได้", StatusTone.Error, state, null, false);
        if (state == EntryState.Waiting)
        {
            ShowEntry(activate: true);
            entry?.ShowFeedback(error);
        }
        feedback.Text = error;
    });

    public void Report(string text, bool warning = true) => Dispatcher.UIThread.Post(() =>
    {
        if (entry is { IsVisible: true }) WindowFeedback.Show(entry, text, warning);
        else if (IsVisible) WindowFeedback.Show(this, text, warning);
        else feedback.Text = text;
    });

    public void AddMessage(string text) => Dispatcher.UIThread.Post(() =>
    {
        if (messages.Count >= 60) messages.RemoveAt(0);
        messages.Add(text);
        emptyChat.IsVisible = false;
        chat.ItemsSource = messages.ToArray();
        chat.ScrollIntoView(text);
    });

    public void ClearMessages() => Dispatcher.UIThread.Post(ClearChat);

    private void ToggleTheme()
    {
        theme.Dark = !theme.Dark;
        Render();
        entry?.RefreshTheme();
    }

    public void ChangeConfiguration(AgentConfig config, bool preserveIdentity = false) => Dispatcher.UIThread.Post(() =>
    {
        this.config = config;
        runtime = null;
        if (!preserveIdentity) administratorStationName = null;
        UpdateTitle();
        if (!preserveIdentity)
        {
            ClearChat();
            feedback.Text = "";
            ApplyStatus("กำลังเชื่อมต่อ LAN", StatusTone.Attention, EntryState.Waiting, null, false);
        }
    });

    private void ClearChat()
    {
        message.Text = "";
        messages.Clear();
        chat.ItemsSource = null;
        emptyChat.IsVisible = true;
    }

    public void BringEntry(bool activate) => Dispatcher.UIThread.Post(() => ShowEntry(activate));

    private void ShowEntry(bool activate)
    {
        if (state != EntryState.Waiting || settings is not null || closingForRoom) return;
        if (IsVisible) Hide();
        entry ??= new StudentEntryWindow(theme, config.DeviceId!, (id, cancel) => runtime?.RequestLogin(id, cancel) ??
            Task.FromResult<string?>("โปรแกรมบนเครื่องผู้ใช้กำลังเริ่มทำงาน ลองอีกครั้ง"),
            cancel => settings is null && !closingForRoom && runtime is { } agent
                ? agent.RequestGuest(cancel)
                : Task.FromResult(false), ToggleTheme);
        entry.BringForward(activate);
    }

    public void ReleaseEntry() => Dispatcher.UIThread.Post(CloseEntry);

    private void CloseEntry()
    {
        var previous = entry;
        entry = null;
        previous?.Dismiss();
    }
}
