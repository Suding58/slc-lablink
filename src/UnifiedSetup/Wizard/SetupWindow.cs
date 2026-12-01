using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Classroom.Client;

namespace ClassroomSetupPreview;

internal sealed partial class SetupWindow : Window
{
    private const double WindowWidth = 1024;
    private const double WindowHeight = 720;
    private const double SidebarWidth = 258;
    private const string DefaultStudentSettingsPassword = "123456789";

    private enum Role { Teacher, Student }
    private enum SetupMode { Install, Update, Repair, Recover }
    private enum Step { Role, Settings, Network, TeacherAccount, StudentLifecycle, Preflight, Update, Repair, Review, Installing, Done }
    private static readonly Step[] TeacherSteps = [Step.Role, Step.Preflight, Step.Settings, Step.Network, Step.TeacherAccount, Step.Review, Step.Installing, Step.Done];
    private static readonly Step[] StudentSteps = [Step.Role, Step.Preflight, Step.Settings, Step.StudentLifecycle, Step.Review, Step.Installing, Step.Done];
    private static readonly Step[] UpdateSteps = [Step.Role, Step.Update, Step.Installing, Step.Done];
    private static readonly Step[] RepairSteps = [Step.Role, Step.Repair, Step.Installing, Step.Done];
    private static readonly Step[] RecoverySteps = [Step.Role, Step.Installing, Step.Done];
    private readonly Dictionary<string, RecoveryInfo> recovery = new(StringComparer.Ordinal);
    private readonly HashSet<string> recoveryScanErrors = new(StringComparer.Ordinal);
    private SetupMode mode;
    private Role? role;
    private Step step;
    private bool dark = true;
    private string room = "ห้องปฏิบัติการ 01";
    private string port = "5078";
    private string studentRoomName = "";
    private string studentStationName = "";
    private bool studentSettingsPasswordInitialized;
    private string studentSettingsPassword = "";
    private string studentSettingsConfirmation = "";
    private AgentConfig? stationProfile;
    private AgentConfig? previousStudentConfig;
    private bool readStudentConfig;
    private bool keepStudentPairing = true;
    private bool usingInstalledStudentProfile;
    private bool preparingStudentProfile;
    private readonly WindowNotificationManager notifications;
    private bool busy;
    private string? operationError;
    private bool teacherAddressConflict;
    private bool teacherDesktopShortcut;
    private bool startTeacherAfterSetup;
    private bool startStudentAfterSetup;
    private bool studentStartFailed;
    private bool existingTeacher => Installer.HasTeacherAccount;
    private bool teacherSettingsRead;
    private bool resetTeacherRoom;
    private bool confirmedRoomReset;
    private CheckBox? roomResetConfirmation;
    private bool keepExistingTeacher;
    private bool SetTeacherAccount => resetTeacherRoom || !existingTeacher || !keepExistingTeacher;
    private const string RoomResetEffects = "ประวัติการใช้งาน การตั้งค่าห้อง บัญชีผู้ดูแล และการจับคู่เดิมจะถูกลบ ต้องจับคู่เครื่องผู้ใช้กับห้องใหม่ผ่านตัวติดตั้ง";
    private string teacherUser = "";
    private string teacherPassword = "";
    private string teacherConfirmation = "";
    private string? teacherRecovery;

    public SetupWindow()
    {
        Title = ProductIdentity.WindowTitle("ตัวติดตั้ง", typeof(SetupWindow).Assembly);
        using (var icon = AssetLoader.Open(new Uri(AssetRoot + "SLC-LabLink.ico")))
            Icon = new WindowIcon(icon);
        ShowInTaskbar = true;
        ApplyTaskbarIcon();
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetWindowSize();
        FontFamily = Niramit;
        Closing += (_, args) =>
        {
            bool mustStart = startStudentAfterSetup && !studentStartFailed;
            args.Cancel = busy || mustStart;
            if (!busy && mustStart) FinishInstallation();
        };
        Opened += (_, _) =>
        {
            ApplyTaskbarIcon();
            SetWindowSize();
            _ = CheckRecoveryAsync();
        };
        RenderPage();
        notifications = new WindowNotificationManager(this) { Position = NotificationPosition.BottomRight, MaxItems = 2 };
    }

    private void ApplyTaskbarIcon()
    {
        if (this.TryGetPlatformHandle() is { HandleDescriptor: "HWND" } platform)
            WindowsTaskbar.RestoreTitleIcon(platform.Handle);
    }

    private bool IsTeacher => role == Role.Teacher;
    private string RoleLabel => IsTeacher ? ProductIdentity.AdministratorRole : ProductIdentity.UserRole;
    private string RoleName => "เครื่อง" + RoleLabel;
    private string RoleIcon => IsTeacher ? "devices" : "laptop";
    private string ExampleAddress => $"https://{TeacherAddress}:{port.Trim()}";
    private Step[] Flow => mode switch
    {
        SetupMode.Update => UpdateSteps,
        SetupMode.Repair => RepairSteps,
        SetupMode.Recover => RecoverySteps,
        _ => IsTeacher ? TeacherSteps : StudentSteps
    };
    private string InstallRole => IsTeacher ? "teacher" : "student";
    private bool IsUpdating => mode == SetupMode.Update;
    private bool IsRepairing => mode == SetupMode.Repair;
    private bool IsRecovering => mode == SetupMode.Recover;
    private bool HasInterruptedRecovery => role.HasValue && mode == SetupMode.Install &&
        recovery.GetValueOrDefault(InstallRole)?.Interrupted == true;
    private bool CanGoBack => !busy && step is not (Step.Role or Step.Done) &&
        (step != Step.Installing || operationError is not null);
    private bool SameVersionOnRolePage => step == Step.Role && mode == SetupMode.Install && role.HasValue &&
        Installer.MatchesBundleVersion(Installer.InstalledVersion(InstallRole));

    private void RenderPage()
    {
        RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var layout = new Grid { Width = WindowWidth, Height = WindowHeight,
            ColumnDefinitions = new ColumnDefinitions($"{SidebarWidth},*"), Background = Paint(CanvasColor) };
        RenderOptions.SetTextRenderingMode(layout, TextRenderingMode.Antialias);
        Put(layout, Sidebar(), 0, 0);
        var content = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Put(layout, content, 1, 0);

        var (title, description) = step switch
        {
            Step.Role when IsUpdating => ("เลือกบทบาทที่จะอัปเดต", $"เลือก {ProductIdentity.Name} ที่ติดตั้งบนเครื่องนี้แล้ว"),
            Step.Role when IsRepairing => ("เลือกบทบาทที่จะซ่อมแซม", $"เลือก {ProductIdentity.Name} ที่ต้องการซ่อมบนเครื่องนี้"),
            Step.Role => ("เลือกบทบาทของเครื่อง", "เลือกตามหน้าที่ของเครื่อง Windows ที่กำลังติดตั้ง"),
            Step.Settings => ($"ตั้งค่า{RoleName}", IsTeacher ? "เตรียมเครื่องนี้เป็นเซิร์ฟเวอร์ของห้องเรียน" : "ตั้งชื่อแสดงของเครื่องและเลือกห้องเรียนที่จะเชื่อมต่อ"),
            Step.Network => ("เลือกเครือข่าย LAN", "เลือกอะแดปเตอร์ที่เครื่องผู้ใช้จะเชื่อมต่อเข้ามา แล้วกดถัดไป"),
            Step.TeacherAccount => ("ตั้งค่าบัญชีผู้ดูแล", "บัญชีนี้ใช้เข้าสู่โปรแกรมและจัดการห้องผ่าน LAN"),
            Step.StudentLifecycle => ("การเริ่มทำงานอัตโนมัติ", "ดูว่าโปรแกรมบนเครื่องผู้ใช้เปิดเองและกลับมาทำงานเมื่อถูกปิดอย่างไร"),
            Step.Preflight => ("ตรวจความพร้อมก่อนตั้งค่า", $"ตรวจ Windows, WebView2 และพื้นที่ว่างสำหรับ{RoleName}"),
            Step.Update => ($"อัปเดตโปรแกรมบน{RoleName}", "ตรวจสอบรุ่นที่พร้อมใช้จากแหล่งอัปเดตของห้องเรียน"),
            Step.Repair => ($"ซ่อมแซมโปรแกรมบน{RoleName}", "ตรวจความพร้อมและคืนไฟล์โปรแกรมโดยเก็บค่าที่ตั้งไว้"),
            Step.Review => ("ตรวจสอบก่อนติดตั้ง", "ยืนยันบทบาทและค่าที่ระบบจะใช้บนเครื่องนี้"),
            Step.Installing when operationError is not null => ("ดำเนินการไม่สำเร็จ", "ตรวจสอบข้อความด้านล่างแล้วลองอีกครั้ง"),
            Step.Installing when IsRecovering => ("กำลังกู้คืน", $"กำลังกู้ไฟล์และการตั้งค่าเดิมสำหรับ{RoleName}"),
            Step.Installing when IsUpdating => ("กำลังอัปเดต", $"กำลังเปลี่ยนรุ่นโปรแกรมสำหรับ{RoleName}"),
            Step.Installing when IsRepairing => ("กำลังซ่อมแซม", $"กำลังตรวจไฟล์โปรแกรมสำหรับ{RoleName}"),
            Step.Installing => ("กำลังติดตั้ง", $"กำลังเตรียมส่วนประกอบสำหรับ{RoleName}"),
            Step.Done when IsRecovering => ("กู้คืนเสร็จสิ้น", $"{RoleName}ผ่านการทดสอบเปิดโปรแกรมรุ่นเดิม"),
            Step.Done when IsUpdating => ("อัปเดตเสร็จสิ้น", $"{RoleName}พร้อมกลับมาใช้งาน"),
            Step.Done when IsRepairing => ("ซ่อมแซมเสร็จสิ้น", $"{RoleName}ผ่านการทดสอบเปิดโปรแกรม"),
            _ => ("ติดตั้งเสร็จสิ้น", $"ติดตั้ง{RoleName}เรียบร้อย")
        };
        var titleBlock = Column(9, Label(title, 33, Ink, FontWeight.SemiBold), Label(description, 15, Muted));
        var theme = new Classroom.Desktop.DesktopTheme { Dark = dark }.ThemeSwitch(() =>
        {
            dark = !dark;
            RenderPage();
        });
        theme.IsEnabled = !busy;
        theme.VerticalAlignment = VerticalAlignment.Top;
        var heading = Split(titleBlock, theme);
        heading.Margin = new Thickness(30, 25, 30, 14);
        Put(content, heading, 0, 0);

        var page = step switch
        {
            Step.Role => RolePage(),
            Step.Settings => SettingsPage(),
            Step.Network => NetworkPage(),
            Step.TeacherAccount => TeacherAccountPage(),
            Step.StudentLifecycle => StudentLifecyclePage(),
            Step.Preflight => PreflightPage(),
            Step.Update => UpdatePage(),
            Step.Repair => RepairPage(),
            Step.Review => ReviewPage(),
            Step.Installing => InstallingPage(),
            _ => mode switch { SetupMode.Repair or SetupMode.Recover => RepairDonePage(), SetupMode.Update => UpdateDonePage(), _ => DonePage() }
        };
        if (step == Step.Done && IsTeacher)
        {
            var launch = new CheckBox { Name = "LaunchTeacherAfterSetup", IsChecked = startTeacherAfterSetup,
                Content = $"เปิด {ProductIdentity.Name} เมื่อกดเสร็จสิ้น" };
            launch.IsCheckedChanged += (_, _) => startTeacherAfterSetup = launch.IsChecked == true;
            page = Column(12, page, Section("เปิดโปรแกรม", launch));
        }
        var body = Column(12, page);
        var margin = new Thickness(30, 0, 30, 17);
        if (OnStudentSettings)
        {
            body.Margin = margin;
            body.VerticalAlignment = VerticalAlignment.Top;
            Put(content, body, 0, 1);
        }
        else
        {
            body.Width = WindowWidth - SidebarWidth - 60;
            Put(content, new Viewbox { Child = body, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = margin }, 0, 1);
        }
        var footer = Footer();
        footer.Name = "SetupFooter";
        Put(content, footer, 0, 2);
        Content = Width >= WindowWidth && Height >= WindowHeight ? layout
            : new Viewbox { Child = layout, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
    }

    private void SetWindowSize()
    {
        var screen = (IsVisible ? Screens.ScreenFromWindow(this) : null) ?? Screens.Primary;
        var scale = screen is null ? 1 : Math.Clamp(Math.Min(
            (screen.WorkingArea.Width / screen.Scaling - 18) / WindowWidth,
            (screen.WorkingArea.Height / screen.Scaling - 50) / WindowHeight), 0.1, 1);
        Width = Math.Floor(WindowWidth * scale);
        Height = Math.Floor(WindowHeight * scale);
    }

    private Control Sidebar()
    {
        var panel = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.Parse("#101E38"), 0),
                new GradientStop(Color.Parse("#192D55"), 1)
            ]
        } };
        var brand = Classroom.Desktop.DesktopTheme.Brand();
        brand.Margin = new Thickness(22, 26, 20, 25);
        Put(panel, brand, 0, 0);
        var steps = Column(4);
        steps.Margin = new Thickness(14, 0);
        var flow = Flow;
        var currentIndex = Array.IndexOf(flow, step);
        for (var i = 0; i < flow.Length; i++)
        {
            var item = flow[i];
            bool current = i == currentIndex;
            bool complete = i < currentIndex;
            var number = complete ? Emblem("check", "#A9F4DB", "#255458", 32, 18) :
                Tile(current ? "#365DCE" : "#23395F", Label((i + 1).ToString(), 15, "#F0F5FF", FontWeight.Medium, true), 10, 32);
            var text = Label(StepName(item), 16, current ? "#FFFFFF" : "#BFD1EF",
                current ? FontWeight.SemiBold : FontWeight.Normal);
            steps.Children.Add(Panel(current ? "#243D72" : "#00101E38", Row(11, number, text), 10,
                new Thickness(10, 5), current ? "#5075CC" : null));
        }
        Put(panel, steps, 0, 1);
        var previewStatus = Row(8, SolarIcon("info-circle", "#C0D2FB", 17),
            Column(3, Label("ผู้พัฒนา", 12, "#AAC1E8"), Label(ProductIdentity.Developer, 14, "#EBF2FF")));
        previewStatus.Margin = new Thickness(25, 10, 18, 24);
        Put(panel, previewStatus, 0, 2);
        return panel;
    }

    private Control RolePage()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 14 };
        Put(grid, RoleCard(Role.Teacher, ProductIdentity.AdministratorRole, "แดชบอร์ดและเซิร์ฟเวอร์ LAN", "ดูหน้าจอ แชร์หน้าจอ และจัดการเครื่องผู้ใช้", "devices"), 0, 0);
        Put(grid, RoleCard(Role.Student, ProductIdentity.UserRole, "โปรแกรมประจำเครื่องผู้ใช้", "เชื่อมต่อและเข้าใช้ด้วยเลขประจำตัว", "laptop"), 1, 0);
        if (HasInterruptedRecovery) return Column(12, grid, RecoveryCallout(recovery[InstallRole]));
        if (role.HasValue && recoveryScanErrors.Contains(InstallRole))
            return Column(12, grid, Callout("info-circle", "ตรวจการกู้คืนไม่ได้",
                "ตรวจสิทธิ์ของโฟลเดอร์ติดตั้งสำหรับบทบาทนี้ แล้วเปิดตัวติดตั้งอีกครั้ง"));
        if (role is null && recovery.Values.Any(item => item.Interrupted))
            return Column(12, grid, Callout("info-circle", "พบการติดตั้งที่ถูกขัดจังหวะ",
                "เลือกบทบาทของเครื่องเพื่อดูไฟล์รุ่นที่ยังอยู่และทางเลือกกู้คืน"));
        if (SameVersionOnRolePage)
        {
            var repair = MakeButton("ซ่อมแซมรุ่นนี้", "settings-minimalistic", () =>
            {
                mode = SetupMode.Repair;
                GoTo(Step.Repair);
            });
            var reinstall = MakeButton("ติดตั้งใหม่", "download-square", () => GoTo(Step.Preflight));
            return Column(14, grid, Callout("check-circle", $"ติดตั้ง v{Installer.BundleVersion} อยู่แล้ว",
                $"โปรแกรมบน{RoleName}เป็นเวอร์ชันเดียวกับตัวติดตั้ง ใช้งานต่อได้เลย", Row(8, repair, reinstall)));
        }
        var hint = mode switch
        {
            SetupMode.Update => Callout("info-circle", "เก็บค่าติดตั้งเดิมระหว่างอัปเดต", "ใช้บทบาทและการตั้งค่าเดิมของเครื่องที่อัปเดต"),
            SetupMode.Repair => Callout("info-circle", "ซ่อมไฟล์โปรแกรมและการเปิดอัตโนมัติ", "ใช้ค่าห้องและค่าเครื่องเดิมที่ติดตั้งไว้"),
            _ => Callout("info-circle", "หนึ่งบทบาทต่อเครื่อง", "ตั้งค่าเครื่องผู้ดูแลก่อน แล้วใช้ที่อยู่ของเครื่องผู้ดูแลตั้งค่าเครื่องผู้ใช้")
        };
        return Column(14, grid, hint);
    }

    private Control TeacherAccountPage()
    {
        var options = Column(10);
        if (existingTeacher && !resetTeacherRoom)
        {
            var keep = new CheckBox { Content = "ใช้บัญชีผู้ดูแลเดิม", IsChecked = keepExistingTeacher };
            keep.IsCheckedChanged += (_, _) =>
            {
                keepExistingTeacher = keep.IsChecked == true;
                ClearStatus();
                RenderPage();
            };
            options.Children.Add(Callout("shield-check", "พบห้องที่ติดตั้งไว้", "ผู้ดูแล Windows สามารถตั้งบัญชีผู้ดูแลใหม่จากตัวติดตั้งนี้ได้", keep));
        }
        if (!SetTeacherAccount) return options;
        teacherRecovery ??= TeacherCredentials.NewRecoveryCode();
        var name = Input("ชื่อบัญชี", "เช่น teacher", teacherUser, value => teacherUser = value);
        name.MaxLength = 64;
        var password = Input("รหัสผ่าน", "อย่างน้อย 8 ตัวอักษร", teacherPassword, value => teacherPassword = value);
        var confirmation = Input("ยืนยันรหัสผ่าน", "กรอกรหัสผ่านอีกครั้ง", teacherConfirmation, value => teacherConfirmation = value);
        password.PasswordChar = confirmation.PasswordChar = '●';
        password.MaxLength = confirmation.MaxLength = 256;
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 12 };
        Put(fields, Field("รหัสผ่าน", password), 0, 0);
        Put(fields, Field("ยืนยันรหัสผ่าน", confirmation), 1, 0);
        var copy = MakeButton("คัดลอกรหัสกู้คืน", "shield-check", async () =>
        {
            if (Clipboard is not { } clipboard) return;
            await clipboard.SetTextAsync(teacherRecovery);
            Status("คัดลอกรหัสกู้คืนแล้ว", false);
        });
        var recovery = new SelectableTextBlock { Text = teacherRecovery, FontSize = 17, FontWeight = FontWeight.Medium };
        options.Children.Add(Section("บัญชีเข้าสู่ระบบ", Column(8, Field("ชื่อบัญชี", name), fields)));
        options.Children.Add(Callout("shield-check", "รหัสกู้คืนบัญชี", "เก็บไว้ในที่ปลอดภัย ใช้ได้หนึ่งครั้งเมื่อกดลืมรหัสผ่าน", Split(recovery, copy)));
        return options;
    }

    private Button RoleCard(Role option, string heading, string subtitle, string details, string icon)
    {
        bool selected = role == option;
        bool teacher = option == Role.Teacher;
        var glyph = teacher ? (dark ? "#CADCFF" : "#3157CE") : (dark ? "#A6F5DE" : "#08796C");
        var glow = teacher ? (dark ? "#2C4581" : "#E4ECFF") : (dark ? "#20544F" : "#DDF6EE");
        var ring = new Border { Width = 23, Height = 23, CornerRadius = new CornerRadius(12),
            BorderBrush = Paint(selected ? glyph : Muted), BorderThickness = new Thickness(selected ? 2 : 1),
            Child = selected ? SolarIcon("check", glyph, 15) : null };
        var emblem = Emblem(icon, glyph, glow, 60, 35);
        emblem.HorizontalAlignment = HorizontalAlignment.Left;
        var copy = Column(8, Label(heading, 25, Ink, FontWeight.SemiBold),
            Column(5, Label(subtitle, 16, Ink, FontWeight.Medium), Label(details, 14, Muted)));
        var content = Column(17, Split(emblem, ring), copy);
        var card = new Button
        {
            Content = content, Background = Paint(selected ? glow : Surface), BorderBrush = Paint(selected ? glyph : Line),
            BorderThickness = new Thickness(selected ? 2 : 1), CornerRadius = new CornerRadius(15),
            Padding = new Thickness(18, 19), MinHeight = 224, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Top
        };
        card.Click += (_, _) =>
        {
            role = option;
            updateCheck = UpdateCheck.Unknown;
            ClearStatus();
            RenderPage();
        };
        AutomationProperties.SetName(card, heading);
        return card;
    }

    private Control SettingsPage()
    {
        if (IsTeacher)
        {
            var roomInput = Input("ชื่อห้องเรียน", "เช่น ห้องปฏิบัติการ 01", room, value => room = value);
            roomInput.MaxLength = LanDiscovery.MaxRoomNameLength;
            var roomField = Field("ชื่อห้องเรียน", roomInput);
            var portField = Field("พอร์ตเซิร์ฟเวอร์", "5078", port, value => port = value);
            var fields = Section("ห้องเรียนและเซิร์ฟเวอร์", Column(12, roomField, portField));
            var shortcut = new CheckBox
            {
                Content = "สร้างทางลัด SLC LabLink บนเดสก์ท็อป", IsChecked = teacherDesktopShortcut,
                Foreground = Paint(Ink), FontSize = 14, MinHeight = 32
            };
            shortcut.IsCheckedChanged += (_, _) => teacherDesktopShortcut = shortcut.IsChecked == true;
            return Column(12, fields, Section("ทางลัด", shortcut), Installer.HasTeacherRoom
                ? TeacherRoomOptions(Installer.ReadTeacherAddress())
                : Callout("global", "เลือกเครือข่าย LAN ในขั้นตอนถัดไป", "เครื่องผู้ใช้ค้นหาห้องจากชื่อที่ตั้งไว้ได้ใน LAN เดียวกัน"));
        }
        if (!readStudentConfig)
        {
            previousStudentConfig = Installer.ReadInstalledStudentConfiguration();
            studentRoomName = previousStudentConfig?.PendingPairing?.RoomName ?? previousStudentConfig?.RoomName ?? studentRoomName;
            studentStationName = previousStudentConfig?.StationName ?? "";
            readStudentConfig = true;
        }
        var stationName = Input("ชื่อแสดงของเครื่อง", "เช่น เครื่องหน้าห้อง หรือ โต๊ะ 01", studentStationName,
            value => studentStationName = value);
        stationName.MaxLength = StationEnrollment.MaxStationNameLength;
        var stationField = Field("ชื่อแสดงของเครื่อง", stationName);
        var caption = Label("เว้นว่างเพื่อใช้รหัสเครื่องที่ระบบกำหนด เช่น PC01", 13, Muted);
        if (stationProfile is { } profile)
            return Column(12, Section("ชื่อเครื่องที่จะแสดงบนเครื่องผู้ดูแล", Column(4, stationField, caption)),
                Callout("shield-check", $"เครื่อง {profile.DeviceId!.ToUpperInvariant()} พร้อมใช้งาน", "กดถัดไปเพื่อตั้งค่าการติดตั้ง"));

        CheckBox? keep = null;
        var name = Input("ชื่อห้องเรียน", "เช่น ห้องปฏิบัติการ 01", studentRoomName, value =>
        {
            if (studentRoomName == value) return;
            studentRoomName = value;
            if (!string.IsNullOrWhiteSpace(value) && keep is not null) keep.IsChecked = false;
        });
        name.MaxLength = LanDiscovery.MaxRoomNameLength;
        var online = MakeButton("จับคู่ตอนติดตั้ง", "link", async () => await PairBeforeInstall());
        var studentFields = Column(9, stationField, caption, Field("ชื่อห้องเรียน", name), FindTeacherRoom(name));
        if (PreviousPairedStudent is { } previous)
        {
            keep = new CheckBox { Content = $"ใช้การจับคู่เดิม ({previous.DeviceId!.ToUpperInvariant()})", IsChecked = keepStudentPairing };
            var hint = Label("พิมพ์ชื่อห้องใหม่หากต้องการเปลี่ยนการจับคู่", 13, Muted);
            void UpdatePairingChoice()
            {
                online.IsVisible = !keepStudentPairing;
                hint.IsVisible = keepStudentPairing;
            }
            keep.IsCheckedChanged += (_, _) =>
            {
                keepStudentPairing = keep.IsChecked == true;
                UpdatePairingChoice();
            };
            UpdatePairingChoice();
            studentFields.Children.Insert(2, keep);
            studentFields.Children.Insert(3, hint);
        }
        name.Loaded += (_, _) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (OnStudentSettings && name.IsEffectivelyVisible)
                    (RetainingStudentPairing ? stationName : name).Focus();
            }, DispatcherPriority.Input);
        };
        return Column(12, Section("เครื่องผู้ใช้และห้องเรียน", studentFields),
            Callout("link", "ติดตั้งได้แม้ผู้ดูแลปิดเครื่อง", "โปรแกรมจะค้นหาห้องและส่งคำขอจับคู่เองหลังติดตั้ง"), online);
    }

    private bool OnStudentSettings => step == Step.Settings && !IsTeacher;
    private AgentConfig? PreviousPairedStudent => previousStudentConfig is { PendingPairing: null, DeviceId: not null } paired ? paired : null;
    private bool RetainingStudentPairing => stationProfile is null && keepStudentPairing && PreviousPairedStudent is not null;
    private AgentConfig? SelectedStudentProfile => stationProfile ?? (RetainingStudentPairing ? PreviousPairedStudent : null);
    private bool WillPairAfterInstallation => !IsTeacher && SelectedStudentProfile is null;
    private string? StudentDisplayName => StationEnrollment.StationName(studentStationName);
    private string StudentNameSummary => StudentDisplayName ?? SelectedStudentProfile?.DeviceId?.ToUpperInvariant()
        ?? "ใช้รหัสเครื่องที่ระบบกำหนด";

    private void ApplyStudentProfile(AgentConfig config, bool installed)
    {
        stationProfile = config;
        usingInstalledStudentProfile = installed;
        ClearStatus();
        RenderPage();
    }

    private Control TeacherRoomOptions(string? address)
    {
        var keep = new RadioButton { GroupName = "TeacherRoom", Content = "เก็บข้อมูลห้องเดิม", IsChecked = !resetTeacherRoom, MinHeight = 30 };
        var reset = new RadioButton { GroupName = "TeacherRoom", Content = "ลบข้อมูลเดิมและสร้างห้องใหม่", IsChecked = resetTeacherRoom, MinHeight = 30 };
        var guidance = Label("", 14, Muted);
        void Update()
        {
            guidance.Text = resetTeacherRoom ? RoomResetEffects :
                address is null ? "ใช้พอร์ตเดิมเพื่อเก็บห้องและโปรไฟล์เครื่องผู้ใช้" :
                $"ใช้พอร์ต {new Uri(address).Port} เพื่อเก็บห้องและโปรไฟล์เครื่องผู้ใช้ เลือก IP ปัจจุบันได้ในขั้นตอนถัดไป";
            guidance.Foreground = Paint(resetTeacherRoom ? ErrorColor : Muted);
        }
        void Select(bool replace)
        {
            resetTeacherRoom = replace;
            confirmedRoomReset = false;
            ClearStatus();
            Update();
        }
        keep.IsCheckedChanged += (_, _) => { if (keep.IsChecked == true) Select(false); };
        reset.IsCheckedChanged += (_, _) => { if (reset.IsChecked == true) Select(true); };
        Update();
        return Section("ข้อมูลห้องเดิม", Column(3, keep, reset, guidance));
    }

    private Control ReviewPage()
    {
        var rows = Column(0, SummaryRow("บทบาท", RoleLabel));
        if (IsTeacher)
        {
            rows.Children.Add(SummaryRow("ชื่อห้องเรียน", room.Trim()));
            rows.Children.Add(SummaryRow("พอร์ตเซิร์ฟเวอร์", port.Trim()));
            rows.Children.Add(SummaryRow("ทางลัดบนเดสก์ท็อป", teacherDesktopShortcut ? "สร้าง" : "ไม่สร้าง"));
        }
        else
        {
            rows.Children.Add(SummaryRow("ชื่อแสดงของเครื่อง", StudentNameSummary));
            if (WillPairAfterInstallation)
                rows.Children.Add(SummaryRow("ชื่อห้องเรียน", studentRoomName.Trim()));
            else
                rows.Children.Add(SummaryRow("รหัสเครื่อง", SelectedStudentProfile!.DeviceId!.ToUpperInvariant()));
            rows.Children.Add(SummaryRow("การจับคู่", WillPairAfterInstallation ? "ค้นหาห้องอัตโนมัติหลังติดตั้ง" : "ใช้การจับคู่ที่ยืนยันแล้ว"));
        }
        rows.Children.Add(SummaryRow("โฟลเดอร์ติดตั้ง", IsTeacher ? Installer.TeacherRoot : Installer.StudentRoot));
        var details = IsTeacher
            ? Callout("global", "เครือข่าย LAN ที่เลือก", TeacherNetwork.Name,
                Label(ExampleAddress, 15, Ink, FontWeight.Medium))
            : Callout("download-square", "ส่วนประกอบ", "โปรแกรมบนเครื่องผู้ใช้ · เปิดเมื่อเข้า Windows · เปิดใหม่เมื่อโปรแกรมหยุด");
        var review = Column(13, Section("ค่าที่จะใช้ติดตั้ง", rows), details);
        roomResetConfirmation = null;
        if (IsTeacher && resetTeacherRoom)
        {
            roomResetConfirmation = new CheckBox { Content = "ยืนยันลบข้อมูลห้องเดิมทั้งหมด", IsChecked = confirmedRoomReset };
            review.Children.Add(Callout("info-circle", "ลบข้อมูลเดิมและสร้างห้องใหม่", RoomResetEffects, roomResetConfirmation));
        }
        return review;
    }

    private Control DonePage()
    {
        var finish = Section("ขั้นตอนต่อไป", IsTeacher
            ? Column(13, Row(10, Emblem("check-circle", Success, GreenFill, 42, 25), Label("พร้อมตั้งค่าเครื่องผู้ใช้", 19, Ink, FontWeight.Medium)),
                Label("กรอกชื่อห้องนี้ในตัวติดตั้งเครื่องผู้ใช้ โปรแกรมจะส่งคำขอเมื่อพบเครื่องผู้ดูแลใน LAN", 15, Muted),
                TeacherLink(ExampleAddress),
                Label(resetTeacherRoom
                    ? $"เปิด {ProductIdentity.TeacherDisplayName} ด้วยบัญชีใหม่ แล้วใช้ตัวติดตั้งเครื่องผู้ใช้เพื่อเลือกห้องและจับคู่ใหม่"
                    : $"เปิด {ProductIdentity.TeacherDisplayName} จาก Start Menu ด้วยบัญชีผู้ดูแลที่ตั้งไว้", 14, Muted))
            : WillPairAfterInstallation
                ? Column(13, Row(10, Emblem("check-circle", Success, GreenFill, 42, 25), Label("ติดตั้งเสร็จ · รอจับคู่", 19, Ink, FontWeight.Medium)),
                    Label(studentRoomName.Trim(), 16, Ink, FontWeight.Medium),
                    Label(StudentNameSummary, 15, Muted),
                    Label("เมื่อเปิดโปรแกรมผู้ดูแล โปรแกรมผู้ใช้จะค้นหาห้องและส่งคำขอเอง", 15, Muted),
                    Label("หากต้องการบล็อกเว็บทั้งเครื่อง ให้ใช้เมนูซ่อมแซมหลังจับคู่เพื่อเปิดใช้ Windows Firewall", 14, Muted))
                : Column(13, Row(10, Emblem("check-circle", Success, GreenFill, 42, 25),
                    Label($"{SelectedStudentProfile!.DeviceId!.ToUpperInvariant()} พร้อมเข้าใช้งาน", 19, Ink, FontWeight.Medium)),
                    Label($"ชื่อแสดงของเครื่อง · {StudentNameSummary}", 15, Muted),
                    Label($"กดเสร็จสิ้นเพื่อเปิด {ProductIdentity.Name} แล้วกรอกเลขประจำตัว", 15, Muted)));
        return Column(12, finish);
    }

    private Control TeacherLink(string address)
    {
        var copy = MakeButton("คัดลอกลิงก์", "clipboard", async () =>
        {
            try
            {
                if (Clipboard is not { } clipboard) return;
                await clipboard.SetTextAsync(address);
                Status("คัดลอกลิงก์เครื่องผู้ดูแลแล้ว", false);
            }
            catch (Exception) { Status("คัดลอกลิงก์ไม่ได้ กรุณาเลือกข้อความแล้วคัดลอก", true); }
        });
        var url = new SelectableTextBlock { Text = address, FontSize = 16, Foreground = Paint(Accent), TextWrapping = TextWrapping.Wrap };
        return Callout("link", "ที่อยู่เครื่องผู้ดูแล", "ที่อยู่สำหรับตรวจสอบการเชื่อมต่อ LAN ของห้อง", Split(url, copy));
    }

    private Control WithInstalledTeacherLink(Control summary)
    {
        var address = Installer.InstalledTeacherAddress(InstallRole);
        return string.IsNullOrWhiteSpace(address) ? summary : Column(12, summary, TeacherLink(address));
    }

    private Border Footer()
    {
        const double navigationWidth = 112;
        var left = Label(step == Step.Done ? $"{ProductIdentity.Name} · เสร็จสิ้น 100%" : $"{ProductIdentity.Name} · Windows x64", 13, Muted);
        var actions = Row(8);
        if (step is Step.Installing or Step.Done)
            actions.Children.Add(MakeButton("เปิดหน้าต่าง Log", "clipboard", ShowInstallLog));
        if (step is Step.Installing or Step.Done && installFailure is not null)
            actions.Children.Add(MakeButton("คัดลอกรายงาน", "clipboard", CopyInstallReport));
        if (CanGoBack)
        {
            var back = MakeButton("ย้อนกลับ", "alt-arrow-left", () => Move(-1));
            back.Width = navigationWidth;
            actions.Children.Add(back);
        }
        switch (step)
        {
            case Step.Role when HasInterruptedRecovery:
                actions.Children.Add(MakeButton("ตั้งค่าและติดตั้งต่อ", "alt-arrow-right", Next, true));
                break;
            case Step.Role when SameVersionOnRolePage:
                actions.Children.Add(MakeButton("ตรวจอัปเดตผ่าน LAN", "refresh", () =>
                {
                    mode = SetupMode.Update;
                    updateCheck = UpdateCheck.Unknown;
                    release = null;
                    GoTo(Step.Update);
                }));
                actions.Children.Add(MakeButton("ปิดตัวติดตั้ง", "check", Close, true));
                break;
            case Step.Role:
                if (mode != SetupMode.Install)
                    actions.Children.Add(MakeButton("ติดตั้งใหม่", "download-square", () => ChangeMode(SetupMode.Install)));
                if (!IsUpdating)
                    actions.Children.Add(MakeButton("อัปเดตโปรแกรม", "refresh", () => ChangeMode(SetupMode.Update)));
                if (!IsRepairing)
                    actions.Children.Add(MakeButton("ซ่อมแซม", "settings-minimalistic", () => ChangeMode(SetupMode.Repair)));
                goto case Step.Settings;
            case Step.Settings:
            case Step.Network:
            case Step.TeacherAccount:
            case Step.StudentLifecycle:
            case Step.Preflight:
                var next = MakeButton("ถัดไป", "alt-arrow-right", Next, true);
                next.Width = navigationWidth;
                next.IsEnabled = step switch
                {
                    Step.Role => role.HasValue,
                    Step.Network => NetworkAvailable,
                    Step.Preflight => readinessPassed,
                    _ => true
                };
                actions.Children.Add(next);
                break;
            case Step.Update:
                var update = MakeButton("อัปเดต", "download-square", StartProgress, true);
                update.IsEnabled = updateCheck == UpdateCheck.Available;
                actions.Children.Add(update);
                break;
            case Step.Review:
                var confirmation = roomResetConfirmation;
                var install = MakeButton(confirmation is null ? "ติดตั้ง" : "ลบข้อมูลและติดตั้ง", "download-square", StartProgress, true);
                if (confirmation is null) install.Width = navigationWidth;
                if (confirmation is not null)
                {
                    install.IsEnabled = confirmedRoomReset;
                    confirmation.IsCheckedChanged += (_, _) => install.IsEnabled = confirmedRoomReset = confirmation.IsChecked == true;
                }
                actions.Children.Add(install);
                break;
            case Step.Repair:
                var repair = MakeButton("เริ่มซ่อมแซม", "settings-minimalistic", StartProgress, true);
                repair.IsEnabled = readinessPassed;
                actions.Children.Add(repair);
                break;
            case Step.Installing when CanGoBack && teacherAddressConflict:
                actions.Children.Add(MakeButton("จัดการข้อมูลห้องเดิม", "settings-minimalistic", () => GoTo(Step.Settings), true));
                break;
            case Step.Done:
                if (IsTeacher)
                {
                    actions.Children.Add(MakeButton("เลือกบทบาทใหม่", "refresh", () =>
                    {
                        role = null;
                        updateCheck = UpdateCheck.Unknown;
                        GoTo(Step.Role);
                    }));
                }
                actions.Children.Add(MakeButton("เสร็จสิ้น", "check", FinishInstallation, true));
                break;
        }
        return Panel(Surface, Split(left, actions), padding: new Thickness(30, 14), edge: Line, borderThickness: new Thickness(0, 1, 0, 0));
    }

    private void Next()
    {
        if (step == Step.Role && role is null) return;
        if (OnStudentSettings && preparingStudentProfile) return;
        string? error = step switch
        {
            Step.Settings when IsTeacher && LanDiscovery.PairingRoomName(room) is null => "กรอกชื่อห้องเรียนไม่เกิน 80 ตัวอักษร",
            Step.Settings when IsTeacher && !ValidPort() => "กรอกพอร์ตเป็นตัวเลขระหว่าง 1 ถึง 65535",
            Step.Settings when !IsTeacher => ValidateStudentSettings(),
            Step.StudentLifecycle when (!StationSettingsPassword.IsConfigured || studentSettingsPassword.Length != 0 ||
                studentSettingsConfirmation.Length != 0) && !StationSettingsPassword.Valid(studentSettingsPassword)
                => "ตั้งรหัสสำหรับ Ctrl+Alt+F11 อย่างน้อย 8 ตัวอักษร",
            Step.StudentLifecycle when studentSettingsPassword != studentSettingsConfirmation => "รหัสตั้งค่าที่กรอกทั้งสองช่องไม่ตรงกัน",
            Step.Network => ValidateNetwork() ?? TeacherEndpointConflict(),
            Step.TeacherAccount when SetTeacherAccount && !TeacherCredentials.ValidNew(new Login(teacherUser.Trim(), teacherPassword))
                => "กรอกชื่อบัญชีไม่เกิน 64 ตัวอักษร และรหัสผ่านอย่างน้อย 8 ตัวอักษร",
            Step.TeacherAccount when SetTeacherAccount && teacherPassword != teacherConfirmation => "รหัสผ่านที่กรอกทั้งสองช่องไม่ตรงกัน",
            Step.Preflight when !readinessPassed => "แก้รายการที่ยังไม่ผ่านแล้วตรวจอีกครั้ง",
            _ => null
        };
        if (error is not null) { Status(error, true); return; }
        Move(1);
    }

    private void Move(int offset)
    {
        if (busy || (offset < 0 && !CanGoBack)) return;
        var flow = Flow;
        var current = Array.IndexOf(flow, step);
        var destination = current + offset;
        if (current >= 0 && (uint)destination < (uint)flow.Length) GoTo(flow[destination]);
    }

    private string StepName(Step item) => item switch
    {
        Step.Role => "บทบาทเครื่อง",
        Step.Settings => "ตั้งค่าเครื่อง",
        Step.Network => "เลือกเครือข่าย LAN",
        Step.TeacherAccount => "บัญชีผู้ดูแล",
        Step.StudentLifecycle => "เริ่มอัตโนมัติ",
        Step.Preflight => "ตรวจความพร้อม",
        Step.Update => "ตรวจสอบอัปเดต",
        Step.Repair => "ตรวจการติดตั้ง",
        Step.Review => "ตรวจสอบ",
        Step.Installing => mode switch { SetupMode.Update => "อัปเดต", SetupMode.Repair => "ซ่อมแซม", SetupMode.Recover => "กู้คืน", _ => "ติดตั้ง" },
        _ => "เสร็จสิ้น"
    };

    private async void StartProgress()
    {
        if (busy || step != (IsRecovering ? Step.Role : IsUpdating ? Step.Update : IsRepairing ? Step.Repair : Step.Review) ||
            (IsTeacher && mode == SetupMode.Install && resetTeacherRoom && !confirmedRoomReset)) return;
        operationError = null;
        teacherAddressConflict = false;
        busy = true;
        void Report(InstallProgress progress) => Dispatcher.UIThread.Post(() => ApplyInstallProgress(progress));
        try
        {
            ResetInstallProgress();
            GoTo(Step.Installing);
            string roleName = InstallRole;
            string? cleanupWarning;
            if (IsRecovering) cleanupWarning = IsTeacher
                ? await Task.Run(() => Installer.RestoreInterruptedInstallation(roleName, Report))
                : await Task.Run(() => StudentOperations.Run(new("recover", DeferStart: true), Report));
            else if (IsUpdating) cleanupWarning = IsTeacher
                ? await Task.Run(() => Installer.Update(roleName, release!, Report))
                : await Task.Run(() => StudentOperations.Run(new("update", Release: release, DeferStart: true), Report));
            else if (IsRepairing) cleanupWarning = IsTeacher
                ? await Task.Run(() => Installer.Repair(roleName, Report))
                : await Task.Run(() => StudentOperations.Run(new("repair", DeferStart: true), Report));
            else if (IsTeacher)
            {
                var network = SelectedNetwork();
                var account = SetTeacherAccount && teacherRecovery is not null
                    ? new TeacherAccountSetup(new Login(teacherUser.Trim(), teacherPassword), teacherRecovery) : null;
                var replace = resetTeacherRoom;
                var shortcut = teacherDesktopShortcut;
                cleanupWarning = await Task.Run(() => Installer.InstallTeacher(network, Report, account, replace, shortcut));
            }
            else
            {
                var config = StudentSettings();
                var keepLocalData = usingInstalledStudentProfile || RetainingStudentPairing;
                if (studentSettingsPassword.Length != 0)
                {
                    StationSettingsPassword.Set(studentSettingsPassword);
                    studentSettingsPassword = studentSettingsConfirmation = "";
                }
                cleanupWarning = await Task.Run(() => StudentOperations.Run(new("install", config, keepLocalData, DeferStart: true), Report));
            }
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (cleanupWarning is not null) ApplyInstallProgress(new(99, cleanupWarning));
            ApplyInstallProgress(new(100, "ดำเนินการเสร็จสิ้น"));
            recovery.Remove(roleName);
            startStudentAfterSetup |= !IsTeacher;
            studentStartFailed = false;
            installClock.Stop();
            installTicker?.Stop();
            busy = false;
            teacherPassword = teacherConfirmation = "";
            teacherRecovery = null;
            keepExistingTeacher = false;
            GoTo(Step.Done);
            if (cleanupWarning is not null) Status(cleanupWarning, true);
        }
        catch (Exception error)
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            installClock.Stop();
            installTicker?.Stop();
            RecordInstallFailure(error);
            busy = false;
            teacherAddressConflict = error is TeacherAddressChanged;
            operationError = error.Message;
            ApplyInstallProgress(new(0, "เกิดข้อผิดพลาด · " + error.Message));
            RenderPage();
        }
    }

    private bool ValidPort() => port.Trim().All(char.IsAsciiDigit)
        && int.TryParse(port, out int number) && number is >= 1 and <= 65535 and not (5079 or 8889);

    private string? ValidateStudentSettings()
    {
        if (!string.IsNullOrWhiteSpace(studentStationName) && StudentDisplayName is null)
            return "ตรวจชื่อแสดงของเครื่องและอักขระที่กรอก";
        return WillPairAfterInstallation && LanDiscovery.PairingRoomName(studentRoomName) is null
            ? "กรอกชื่อห้องเรียนให้ตรงกับเครื่องผู้ดูแล" : null;
    }

    private AgentConfig StudentSettings()
    {
        if (ValidateStudentSettings() is { } error) throw new InvalidDataException(error);
        if (WillPairAfterInstallation)
        {
            var roomName = LanDiscovery.PairingRoomName(studentRoomName)!;
            var previous = previousStudentConfig?.PendingPairing;
            var pairing = previous?.RoomName == roomName ? previous : DeferredStationPairing.Create(roomName);
            return new AgentConfig("", PendingPairing: pairing, StationName: StudentDisplayName);
        }
        return SelectedStudentProfile! with { StationName = StudentDisplayName };
    }

    private void GoTo(Step destination)
    {
        if (busy && destination != Step.Installing) return;
        ClearStatus();
        confirmedRoomReset = false;
        step = destination;
        if (destination == Step.Role)
        {
            if (IsRecovering) mode = SetupMode.Install;
            teacherSettingsRead = false;
            teacherDesktopShortcut = false;
            startTeacherAfterSetup = false;
            resetTeacherRoom = false;
            stationProfile = null;
            usingInstalledStudentProfile = false;
            studentRoomName = "";
            studentStationName = "";
            studentSettingsPasswordInitialized = false;
            studentSettingsPassword = studentSettingsConfirmation = "";
            previousStudentConfig = null;
            readStudentConfig = false;
            keepStudentPairing = true;
        }
        if (destination == Step.StudentLifecycle && !studentSettingsPasswordInitialized)
        {
            studentSettingsPasswordInitialized = true;
            if (!StationSettingsPassword.IsConfigured)
                studentSettingsPassword = studentSettingsConfirmation = DefaultStudentSettingsPassword;
        }
        if (destination == Step.Settings && IsTeacher && !teacherSettingsRead)
        {
            teacherSettingsRead = true;
            keepExistingTeacher = existingTeacher;
            if (Uri.TryCreate(Installer.ReadTeacherAddress(), UriKind.Absolute, out var oldAddress))
                port = oldAddress.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (Installer.ReadTeacherRoomName() is { Length: > 0 } oldRoom) room = oldRoom;
        }
        if (destination == Step.Network && !NetworkAvailable)
        {
            DiscoverAdapters();
            return;
        }
        if (destination is Step.Preflight or Step.Repair)
        {
            CheckReadiness();
            return;
        }
        RenderPage();
    }

    private void ClearStatus() => notifications.CloseAll();

    private void Status(string text, bool isWarning)
    {
        if (text.Length == 0) { ClearStatus(); return; }
        notifications.Show(new Notification(isWarning ? "แจ้งเตือน" : ProductIdentity.Name, text,
            isWarning ? NotificationType.Warning : NotificationType.Information,
            TimeSpan.FromSeconds(isWarning ? 7 : 4)));
    }
}
