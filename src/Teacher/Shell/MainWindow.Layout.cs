using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using Classroom.Client;
using Classroom.Desktop;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private readonly DesktopTheme theme = new();
    private readonly NativePlayer Player = new();
    private readonly ListBox DeskList = new();
    private readonly TextBox DeskSearch = new() { Watermark = "ค้นหาเครื่องหรือผู้ใช้" };
    private readonly ComboBox DeskSort = new() { MinWidth = 157, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Slider DeskGridSize = new() { Minimum = 144, Maximum = 352, Value = 208, Width = 130,
        TickFrequency = 8, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border overviewToolbar = new();
    private string[] visibleDeskIds = [];
    private readonly ListBox ChatList = new();
    private readonly ListBox ChatTargets = new();
    private readonly Border chatContent = new();
    private TextBlock chatName = null!;
    private TextBlock chatStatus = null!;
    private TextBlock chatEmpty = null!;
    private Button chatSend = null!;
    private bool refreshingChatTargets;
    private readonly TextBox NoticeText = new() { MaxLength = 240, Watermark = "ข้อความถึงเครื่องที่เลือก" };
    private readonly TextBox UserName = new() { MaxLength = 64, Height = InputHeight };
    private readonly TextBox Password = new() { PasswordChar = '●', MaxLength = 256, Height = InputHeight };
    private readonly Button SignInButton = new() { IsDefault = true };
    private readonly Button BroadcastButton = new();
    private readonly TextBlock loginServerState = new();
    private readonly TextBlock deskListEmpty = new() { TextWrapping = TextWrapping.Wrap, IsHitTestVisible = false,
        Text = "ยังไม่มีเครื่องผู้ใช้เชื่อมต่อ", Margin = new Thickness(5, 11, 5, 0) };
    private readonly TextBox FilterDevice = new() { Watermark = "ทุกเครื่อง" };
    private readonly TextBox FilterStudent = new() { Watermark = "ค้นหาเลขประจำตัว" };
    private readonly ComboBox FilterType = new() { SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CalendarDatePicker Since = new() { Watermark = "เริ่มวันที่", Height = InputHeight };
    private readonly CalendarDatePicker Until = new() { Watermark = "ถึงวันที่", Height = InputHeight };
    private readonly DataGrid History = new() { IsReadOnly = true, AutoGenerateColumns = false };
    private readonly Dictionary<string, Control> pages = [];
    private readonly Border sidebar = new();
    private readonly Border login = new();
    private readonly LoginWindowRegion loginRegion = new();
    private readonly Border titleBar = new() { Height = 32, IsVisible = false, IsHitTestVisible = false };
    private readonly Border settings = new();
    private readonly Border management = new();
    private readonly Border manageHeading = new();
    private readonly Grid dashboard = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
    private readonly Grid workspace = new();
    private CompactStatusStrip strip = null!;
    private readonly LanTrafficMeter lanTraffic = new();
    private ManagementWindow? managementPage;
    private WindowNotificationManager notifications = null!;
    private bool signedIn;
    private Size dashboardSize = new(1240, 780);
    private (bool Sharing, bool Frozen)? styledBroadcast;
    private string page = "live";
    private string serverState = "กำลังเริ่มเซิร์ฟเวอร์";
    private StatusTone serverTone = StatusTone.Attention;
    private int? onlineCount;
    private int totalCount;
    private string? broadcastLine;

    private void BuildLayout()
    {
        Width = 1240;
        Height = 780;
        MinWidth = 855;
        MinHeight = 580;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = WindowIcon();
        TransparencyLevelHint = [WindowTransparencyLevel.None];
        theme.Apply(this);
        ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.PreferSystemChrome;
        ExtendClientAreaTitleBarHeightHint = titleBar.Height;
        PropertyChanged += (_, change) =>
        {
            if (change.Property == IsExtendedIntoWindowDecorationsProperty)
                titleBar.IsVisible = signedIn && IsExtendedIntoWindowDecorations;
            if (change.Property == ClientSizeProperty || change.Property == WindowStateProperty)
                UpdateLoginRegion();
        };
        ScalingChanged += (_, _) => UpdateLoginRegion();
        Opened += (_, _) => UpdateLoginRegion();
        strip = new CompactStatusStrip(theme);
        var frame = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        var screen = new Grid();
        Put(screen, dashboard, 0);
        Put(screen, login, 0);
        Put(frame, titleBar, 0);
        Put(frame, screen, 0, 1);
        Content = frame;
        notifications = new WindowNotificationManager(this) { Position = NotificationPosition.BottomRight, MaxItems = 3 };

        Put(dashboard, sidebar, 0);
        var body = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        Put(dashboard, body, 1);
        Put(body, workspace, 0);
        Put(body, strip, 0, 1);
        InitializeOverview();
        FilterType.ItemsSource = new[]
        {
            new ComboBoxItem { Content = "ทุกเหตุการณ์", Tag = "all" }, new ComboBoxItem { Content = "เข้าเว็บไซต์", Tag = "web" },
            new ComboBoxItem { Content = "ใช้แอป", Tag = "app" }, new ComboBoxItem { Content = "เข้าสู่ระบบ", Tag = "login" },
            new ComboBoxItem { Content = "เข้าโดยไม่ระบุเลข", Tag = "guest_login" },
            new ComboBoxItem { Content = "ออกจากระบบ", Tag = "logout" },
            new ComboBoxItem { Content = "บันทึกโปรแกรม (Log)", Tag = "runtime" },
            new ComboBoxItem { Content = "ข้อผิดพลาด", Tag = "errors" }
        };
        FilterType.SelectedIndex = 0;
        InitializeHistory();
        SignInButton.Click += OnSignIn;
        UserName.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Password.Focus(); e.Handled = true; } };
        BroadcastButton.Click += OnBroadcast;
        InitializeChat();
        ChatTargets.SelectionChanged += (_, _) => { if (!refreshingChatTargets) SelectChat(); };
        NoticeText.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || !chatSend.IsEnabled) return;
            args.Handled = true;
            OnNotice(NoticeText, new RoutedEventArgs());
        };
        OpenPage("live");
        historyTimer.Tick += async (_, _) => { if (historyRead is null && historyFilter is not null) await RefreshHistory(); };
        RefreshTheme();
        SetSignedIn(false);
    }

    private void RefreshTheme()
    {
        theme.Apply(this);
        if (!signedIn) Background = Paint(theme.Surface);
        var caption = theme.Text(Title ?? ProductIdentity.Name, 14);
        caption.TextWrapping = TextWrapping.NoWrap;
        var brand = Row(8, BrandMark(), caption);
        brand.Margin = new Thickness(11, 0, 150, 0);
        titleBar.Background = Paint(theme.Surface);
        titleBar.Child = brand;
        strip.ApplyTheme(theme);
        deskListEmpty.Foreground = Paint(theme.Muted);
        UserName.Watermark = "กรอกชื่อบัญชี";
        Password.Watermark = "กรอกรหัสผ่าน";
        theme.InputIcon(UserName, "user-rounded");
        theme.InputIcon(Password, "lock-keyhole");
        AutomationProperties.SetName(UserName, "ชื่อบัญชีผู้ดูแล");
        AutomationProperties.SetName(Password, "รหัสผ่าน");
        var reveal = theme.IconAction("แสดงรหัสผ่าน", IconFor("eye"), () => Password.RevealPassword = !Password.RevealPassword, 34);
        reveal.Background = Brushes.Transparent;
        reveal.Click += (_, _) =>
        {
            reveal.Content = IconFor(Password.RevealPassword ? "eye-closed" : "eye");
            var label = Password.RevealPassword ? "ซ่อนรหัสผ่าน" : "แสดงรหัสผ่าน";
            AutomationProperties.SetName(reveal, label);
            ToolTip.SetTip(reveal, label);
        };
        Password.InnerRightContent = reveal;
        StyleAction(SignInButton, "เข้าสู่ระบบ", "login-2", primary: true);
        var forgot = Button("ลืมรหัสผ่าน", "lock-unlocked", () => _ = AccountDialog(recover: true));
        foreach (var action in new[] { SignInButton, forgot })
        {
            action.Height = InputHeight;
            action.HorizontalAlignment = HorizontalAlignment.Stretch;
            action.HorizontalContentAlignment = HorizontalAlignment.Center;
        }
        var minimize = theme.IconAction("ย่อหน้าต่าง", new Border
        {
            Width = 12, Height = 2, CornerRadius = new CornerRadius(1), Background = Paint(theme.Accent)
        }, () => WindowState = WindowState.Minimized);
        var close = theme.IconAction("ปิดหน้าต่าง", IconFor("close-circle"), Close);
        var windowActions = Row(6, theme.ThemeSwitch(ToggleTheme), minimize, close);
        login.Child = null;
        foreach (var field in new Control[] { UserName, Password, SignInButton, loginServerState })
            if (field.Parent is Panel parent) parent.Children.Remove(field);
        loginServerState.FontSize = 12;
        var form = Column(10, theme.Text("เข้าสู่ระบบผู้ดูแล", 30, bold: true),
            Column(5, theme.Text("ชื่อบัญชีผู้ดูแล", 13, bold: true), UserName),
            Column(5, theme.Text("รหัสผ่าน", 13, bold: true), Password),
            SignInButton, forgot, loginServerState);
        login.Child = theme.SignIn(form, false, Title ?? ProductIdentity.Name, windowActions,
            onBrand: logo => logo.PointerPressed += (_, args) =>
            {
                if (args.GetCurrentPoint(logo).Properties.IsLeftButtonPressed) BeginMoveDrag(args);
            }, opaque: true, radius: LoginWindowRegion.Radius);
        UpdateStrip();
        BuildOverviewControls();
        viewer?.RefreshAppearance();
        chatHeading!.Child = Heading("ข้อความ", "สนทนากับเครื่องผู้ใช้และดูประวัติรายเครื่อง");
        BuildChatContent();
        historyHeading!.Child = Heading("ประวัติการใช้งาน", "ดูเว็บไซต์ แอป การเข้า–ออกระบบ และบันทึกโปรแกรม");
        BuildHistoryControls();
        manageHeading.Child = Heading("จัดการเครื่อง", "เลือกเครื่องแล้วจัดการเว็บ แอป เสียง และไฟล์");
        settings.Child = SettingsPage();
        RefreshRoomWorkflowAppearance();
        DrawSidebar();
        playerWeb?.Profile.PreferredColorScheme = theme.Dark ?
            Microsoft.Web.WebView2.Core.CoreWebView2PreferredColorScheme.Dark : Microsoft.Web.WebView2.Core.CoreWebView2PreferredColorScheme.Light;
        Player.SetBackground(System.Drawing.ColorTranslator.FromHtml(theme.Canvas));
    }

    private void ToggleTheme()
    {
        theme.Dark = !theme.Dark;
        RefreshTheme();
    }

    private void ShowFeedback(string message, bool warning = true) =>
        notifications.Show(new Notification(warning ? "แจ้งเตือน" : ProductIdentity.Name, message,
            warning ? NotificationType.Warning : NotificationType.Information,
            TimeSpan.FromSeconds(warning ? 7 : 4)));

    private Control IconFor(string icon, int size = 18) => DesktopTheme.Icon(icon, theme.Accent, size);
    private Button Button(string label, string icon, Action click, bool primary = false)
    {
        var button = theme.Action(label, icon, primary);
        button.Click += (_, _) => click();
        return button;
    }

    private void StyleAction(Button button, string name, string icon, bool primary = false)
    {
        var style = theme.Action(name, icon, primary);
        var content = style.Content;
        style.Content = null;
        button.Content = content;
        button.Background = style.Background;
        button.BorderBrush = style.BorderBrush;
        button.BorderThickness = style.BorderThickness;
        button.CornerRadius = style.CornerRadius;
        button.Padding = style.Padding;
        button.Height = style.Height;
        button.VerticalContentAlignment = style.VerticalContentAlignment;
        if (!button.Classes.Contains("glass-action")) button.Classes.Add("glass-action");
        AutomationProperties.SetName(button, name);
    }

    private void DrawSidebar()
    {
        var rail = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Width = 70,
            Background = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = [new GradientStop(Color.Parse("#0D1C33"), 0), new GradientStop(Color.Parse("#16264B"), 1)] } };
        var logo = BrandMark();
        logo.Width = logo.Height = 35;
        logo.HorizontalAlignment = HorizontalAlignment.Center;
        logo.Margin = new Thickness(0, 14, 0, 10);
        Put(rail, logo, 0);
        var menu = Column(7, Nav("ภาพสด", "monitor", "live", "#9CCEFF", "#234972"),
            Nav("จัดการเครื่อง", "devices", "manage", "#8FEBCE", "#204B50"),
            Nav("เครื่องมือห้อง", "clipboard", "workflow", "#9CE5EF", "#214759"),
            Nav("ข้อความ", "chat-round-dots", "chat", "#DAB9FF", "#473C68"),
            Nav("ประวัติการใช้งาน", "history", "history", "#FFCA94", "#544234"),
            Nav("ตั้งค่า", "settings-minimalistic", "settings", "#B8C9FF", "#3B486A"));
        menu.Margin = new Thickness(9, 13, 9, 0);
        Put(rail, menu, 0, 1);
        var bottom = Column(6,
            new Border { Height = 1, Background = Paint("#34486A"), Margin = new Thickness(4, 0, 4, 4) },
            NavButton(theme.Dark ? "โหมดสว่าง" : "โหมดมืด", theme.Dark ? "sun" : "moon", ToggleTheme, "#F1CE91", "#544234"),
            NavButton("ออกจากระบบ", "logout-2", () => _ = SignOut(), "#FFB8C1", "#503749"));
        bottom.Margin = new Thickness(9, 0, 9, 12);
        Put(rail, bottom, 0, 2);
        sidebar.Child = rail;
    }

    private Button Nav(string label, string icon, string destination, string accent, string fill) =>
        NavButton(label, icon, () => OpenPage(destination), accent, fill, page == destination);

    private Button NavButton(string label, string icon, Action click, string accent, string fill, bool active = false)
    {
        var button = new Button
        {
            Content = DesktopTheme.Icon(icon, accent, 22),
            HorizontalAlignment = HorizontalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Paint(fill), BorderBrush = active ? Paint(accent) : Brushes.Transparent,
            BorderThickness = new Thickness(active ? 2 : 1), Padding = new Thickness(0),
            CornerRadius = new CornerRadius(11), Width = 44, Height = 44
        };
        button.Classes.Add("glass-action");
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    private Border? liveHeading, deskPanel, chatHeading, historyHeading;

    private void CreatePages()
    {
        liveHeading = new Border();
        chatHeading = new Border();
        historyHeading = new Border();
        var live = PageGrid(liveHeading);
        var liveContent = new Grid { ColumnDefinitions = new ColumnDefinitions("234,*"), ColumnSpacing = 14 };
        var deskColumn = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 8 };
        Put(deskColumn, overviewRailHeader, 0);
        var stationList = new Grid();
        stationList.Children.Add(DeskList);
        stationList.Children.Add(deskListEmpty);
        Put(deskColumn, stationList, 0, 1);
        deskPanel = Box(theme.Surface, deskColumn, 13, new Thickness(12), theme.Line);
        Put(liveContent, deskPanel, 0);
        var overview = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 9 };
        Put(overview, overviewToolbar, 0);
        Put(overview, Player, 0, 1);
        Put(liveContent, overview, 1);
        Put(live, liveContent, 0, 1);
        pages["live"] = live;

        var chat = PageGrid(chatHeading);
        Put(chat, chatContent, 0, 1);
        pages["chat"] = chat;

        var history = PageGrid(historyHeading);
        Put(history, historyContent, 0, 1);
        pages["history"] = history;

        pages["settings"] = settings;
        var managementView = PageGrid(manageHeading);
        Put(managementView, management, 0, 1);
        pages["manage"] = managementView;

        var roomWorkflow = PageGrid(roomWorkflowHeading);
        Put(roomWorkflow, roomWorkflowContent, 0, 1);
        pages["workflow"] = roomWorkflow;
        foreach (var view in pages.Values)
        {
            view.Margin = new Thickness(22, 16, 22, 18);
            workspace.Children.Add(view);
        }
    }

    private static Grid PageGrid(Control heading)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 13 };
        Put(grid, heading, 0);
        return grid;
    }

    private Control Heading(string title, string subtitle, Control? actions = null)
    {
        var titleBlock = Column(2, theme.Text(title, 30, bold: true), theme.Text(subtitle, 14, theme.Muted));
        if (actions is null) return titleBlock;
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 9 };
        Put(row, titleBlock, 0);
        Put(row, actions, 1);
        return row;
    }

    private Control LiveActions()
    {
        if (BroadcastButton.Parent is Panel parent) parent.Children.Remove(BroadcastButton);
        styledBroadcast = null;
        UpdateBroadcastButton();
        var lockButton = theme.Action("ล็อกเครื่อง", "lock");
        lockButton.Click += OnLockSettings;
        return Row(8, lockButton, Button("ขยายจอ", "full-screen", OpenSelected), BroadcastButton);
    }

    private void UpdateBroadcastButton()
    {
        var frozen = broadcast && !BroadcastLives;
        if (styledBroadcast == (broadcast, frozen)) return;
        styledBroadcast = (broadcast, frozen);
        StyleAction(BroadcastButton, frozen ? "กำลังค้างภาพ" : broadcast ? "กำลังส่งจอ" : "ส่งจอผู้ดูแล",
            frozen ? "clock-circle" : "screen-share", true);
        if (broadcast)
        {
            BroadcastButton.Background = Paint(frozen ? "#86531C" : theme.Dark ? "#9A384F" : "#AE334D");
            BroadcastButton.BorderBrush = Paint(frozen ? "#C58A45" : theme.Dark ? "#EE7890" : "#A12843");
        }
    }

    private Control SettingsPage()
    {
        var info = Column(11, theme.Text("บัญชีผู้ดูแล", 21, bold: true),
            theme.Text("เปลี่ยนชื่อบัญชี รหัสผ่าน และออกชุดรหัสกู้คืน", 14, theme.Muted),
            Row(8, Button("ตั้งค่าบัญชีผู้ดูแล", "shield-check", () => _ = AccountDialog(recover: false)),
                Button("แหล่งข้อมูลนักเรียน", "folder-with-files", () => _ = StudentSourceDialog())));
        var enrollment = Column(11, theme.Text("จับคู่เครื่องผู้ใช้", 21, bold: true),
            theme.Text("เครื่องผู้ใช้ค้นหาจากชื่อห้องและส่งคำขอให้ผู้ดูแลอนุมัติ", 14, theme.Muted),
            Row(8, Button("คำขอจับคู่", "link", () => _ = EnrollmentDialog()),
                Button("เครื่องที่จับคู่แล้ว", "devices", () => _ = PairedStationsDialog(this)),
                Button("ไฟล์ห้องแบบเดิม", "folder-with-files", () => _ = RoomSetupDialog())));
        var openLog = Button("เปิดโฟลเดอร์ Log", "folder-with-files", () =>
        {
            try
            {
                var folder = Directory.CreateDirectory(Program.Journal.Folder).FullName;
                using var opened = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                ShowFeedback("เปิดโฟลเดอร์ Log ไม่สำเร็จ");
                Program.Journal.Write("log_folder_open_error", error: error);
            }
        });
        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = Column(16, Heading("ตั้งค่า", "บัญชีและการเชื่อมต่อของห้อง"),
                TeacherConnectionCard(),
                Box(theme.Surface, info, 14, new Thickness(17), theme.Line),
                Box(theme.Surface, enrollment, 14, new Thickness(17), theme.Line),
                AboutCard(openLog))
        };
    }

    private Control TeacherConnectionCard()
    {
        var origin = automaticLan && configuredLanOrigin is { } configured
            ? LanDiscovery.PreferredOrigin(configured)
            : api?.Origin;
        var heading = Row(9, DesktopTheme.Icon("global", theme.Accent, 22), theme.Text("ที่อยู่เครื่องผู้ดูแล", 21, bold: true));
        var hint = theme.Text(origin switch
        {
            null => "ยังไม่มีที่อยู่เชื่อมต่อ",
            { IsLoopback: true } => "ที่อยู่นี้เปิดได้เฉพาะบนเครื่องผู้ดูแล",
            _ => "เครื่องผู้ใช้ค้นหาห้องนี้ผ่าน LAN"
        }, 14, theme.Muted);
        var ip = theme.Text(origin?.IdnHost ?? "—", 16, bold: true);
        ip.Name = "TeacherConnectionHost";
        var port = theme.Text(origin?.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—", 16, bold: true);
        port.Name = "TeacherConnectionPort";
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("190,Auto"), ColumnSpacing = 24 };
        Put(fields, Column(3, theme.Text("IP / ชื่อเครื่อง", 13, theme.Muted), ip), 0);
        Put(fields, Column(3, theme.Text("พอร์ต", 13, theme.Muted), port), 1);
        var warning = theme.Text("IP นี้ยังไม่อยู่บนอะแดปเตอร์ LAN ที่เปิดใช้งานของเครื่องผู้ดูแล", 13, theme.Warn);
        if (localServer is not null && origin is { IsLoopback: false } && IPAddress.TryParse(origin.IdnHost, out var boundAddress))
        {
            try
            {
                warning.IsVisible = !NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
                    adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                    adapter.GetIPProperties().UnicastAddresses.Any(address => address.Address.Equals(boundAddress)));
            }
            catch (NetworkInformationException) { warning.IsVisible = false; }
        }
        else warning.IsVisible = false;
        return Box(theme.Surface, Column(9, heading, hint, fields, warning), 14, new Thickness(17), theme.Line);
    }

    private void OpenPage(string destination)
    {

        if (pages.Count == 0) CreatePages();
        page = destination;
        foreach (var (name, view) in pages) view.IsVisible = name == page;
        Player.SetPresentationVisible(dashboard.IsVisible && page == "live");
        if (destination == "manage" && api?.Token is not null)
        {
            if (managementPage is null)
            {
                managementPage = new ManagementWindow(api, desks, (DeskList.SelectedItem as DeskRow)?.Id, RenameStation, audio!);
                management.Child = managementPage;
            }
            managementPage.Resume();
        }
        else managementPage?.Pause();
        if (destination == "chat")
        {
            UpdateChatTargets();
            if (api is { Token: not null } service) _ = RefreshChat(service);
        }
        if (destination == "history" && api?.Token is not null)
        {
            ApplyHistoryFilters();
            historyTimer.Start();
        }
        else StopHistory();
        if (destination == "settings") settings.Child = SettingsPage();
        UpdateRoomWorkflow();
        DrawSidebar();
    }

    private void SetSignedIn(bool value)
    {
        if (signedIn && !value && WindowState == WindowState.Normal)
            dashboardSize = new Size(Width, Height);
        signedIn = value;
        dashboard.IsVisible = value;
        login.IsVisible = !value;
        strip.IsVisible = value;
        SetWindowForSignIn(!value);
        Player.SetPresentationVisible(value && page == "live");
        if (!value)
        {
            ClearEnrollmentRequests();
            ClearRoomWorkflow();
            managementPage?.Dispose();
            managementPage = null;
            management.Child = null;
        }
        UpdateStrip();
    }

    private void SetWindowForSignIn(bool signIn)
    {
        var screen = IsVisible ? Screens.ScreenFromWindow(this) : null;
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
        Background = Paint(signIn ? theme.Surface : theme.Canvas);
        SystemDecorations = signIn ? SystemDecorations.None : SystemDecorations.Full;
        ExtendClientAreaToDecorationsHint = !signIn;
        CanResize = !signIn;
        if (!signIn)
        {
            if (this.TryGetPlatformHandle() is { } platform)
                WindowsTaskbar.RestoreTitleIcon(platform.Handle);
        }
        titleBar.IsVisible = !signIn && IsExtendedIntoWindowDecorations;
        MinWidth = signIn ? 360 : 855;
        MinHeight = signIn ? 400 : 580;
        Width = signIn ? 486 : dashboardSize.Width;
        Height = signIn ? 472 : dashboardSize.Height;
        if (screen is { } display && WindowState == WindowState.Normal)
        {
            var area = display.WorkingArea;
            int left = area.X + Math.Max(0, (area.Width - (int)(Width * display.Scaling)) / 2);
            int top = area.Y + Math.Max(0, (area.Height - (int)(Height * display.Scaling)) / 2);
            Position = new PixelPoint(left, top);
        }

        if (signIn) UpdateLoginRegion();
        else
        {
            UpdateLayout();
            loginRegion.Clear(this);
        }
    }

    private void UpdateLoginRegion()
    {
        if (!signedIn && SystemDecorations == SystemDecorations.None && WindowState == WindowState.Normal)
            loginRegion.Apply(this);
    }

    private void UpdateStrip()
    {
        if (strip is null) return;
        loginServerState.Text = serverState;
        loginServerState.Foreground = Paint(serverTone == StatusTone.Ready ? theme.Success : theme.Warn);
        var items = new List<StatusItem> { new("global", serverState, serverTone, Detail: api?.Origin.Authority) };
        if (api?.Token is not null && onlineCount is { } count)
        {
            items.Add(new("devices", totalCount == 0 ? "ออนไลน์ 0 เครื่อง" : $"ออนไลน์ {count}/{totalCount} เครื่อง",
                Detail: $"ออฟไลน์ {totalCount - count} เครื่อง"));
            if (count > 0)
                items.Add(new("monitor", $"ภาพพร้อม {desks.Count(desk => desk.Online && desk.Video)}/{count}",
                    Detail: "จำนวนเครื่องออนไลน์ที่รายงานว่าพร้อมส่งภาพ", HideBelowWidth: broadcastLine is null ? 690 : 980));
        }
        var lan = signedIn && WindowState != WindowState.Minimized ? configuredLanOrigin ?? api?.Origin : null;
        if (lanTraffic.Read(lan, followLocalLan: automaticLan) is { } traffic)
            items.Add(traffic with { HideBelowWidth = broadcastLine is null ? 520 : 800 });
        if (broadcastLine is not null) items.Add(new("screen-share", broadcastLine, StatusTone.Active, OnRight: true));
        strip.Set(items.ToArray());
    }
}
