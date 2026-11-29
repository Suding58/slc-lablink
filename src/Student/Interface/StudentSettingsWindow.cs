using Avalonia;
using Avalonia.Controls;
using Classroom.Client;
using Classroom.Desktop;
using static Classroom.Desktop.DesktopTheme;
using HorizontalAlignment = Avalonia.Layout.HorizontalAlignment;
using TextBox = Avalonia.Controls.TextBox;
using Control = Avalonia.Controls.Control;

namespace Classroom.Student;

internal sealed class StudentSettingsWindow : Window
{
    private readonly DesktopTheme theme;
    private readonly AgentConfig initial;
    private readonly string? currentRoom;
    private readonly string? administratorStationName;
    private readonly Func<AgentConfig, Task<string?>> save;
    private static long nextAttempt;

    internal StudentSettingsWindow(DesktopTheme theme, AgentConfig initial, string? reportedRoom, Func<AgentConfig, Task<string?>> save,
        string? administratorStationName = null)
    {
        this.theme = theme;
        this.initial = initial;
        this.save = save;
        this.administratorStationName = administratorStationName;
        currentRoom = reportedRoom ?? initial.PendingPairing?.RoomName ?? initial.RoomName;
        Title = ProductIdentity.WindowTitle("ตั้งค่าเครื่องผู้ใช้", typeof(StudentSettingsWindow).Assembly);
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize = false;
        Icon = WindowIcon();
        theme.Apply(this);
        ShowPassword();
    }

    private void ShowPassword()
    {
        var cancel = theme.Action("ปิด", "close-circle");
        cancel.Click += (_, _) => Close();
        if (!StationSettingsPassword.IsConfigured)
        {
            Page("ตั้งค่าเครื่องผู้ใช้", theme.Text("ยังไม่มีรหัสตั้งค่าเครื่อง เปิดตัวติดตั้งในสิทธิ์ผู้ดูแล Windows เพื่อตั้งรหัสที่ขั้นตอนเริ่มอัตโนมัติ", 15, theme.Muted), cancel);
            return;
        }

        var password = theme.Input("รหัสตั้งค่าเครื่อง", "กรอกรหัสที่ตั้งตอนติดตั้ง");
        password.PasswordChar = '●';
        password.MaxLength = 128;
        theme.InputIcon(password, "lock");
        var feedback = theme.Text("", 14, theme.Warn);
        feedback.IsVisible = false;
        var unlock = theme.Action("ปลดล็อก", "lock", true);
        unlock.IsDefault = true;
        unlock.Click += (_, _) =>
        {
            var now = Environment.TickCount64;
            if (now >= nextAttempt && StationSettingsPassword.Verify(password.Text ?? ""))
            {
                password.Text = "";
                ShowSettings();
                return;
            }
            feedback.Text = now < nextAttempt ? "รอสักครู่ก่อนลองอีกครั้ง" : "รหัสตั้งค่าไม่ถูกต้อง";
            if (now >= nextAttempt) nextAttempt = now + 1500;
            feedback.IsVisible = true;
            password.SelectAll();
            password.Focus();
        };
        var actions = Row(8, cancel, unlock);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        Page("ปลดล็อกการตั้งค่า", theme.Text("ใช้รหัสของเครื่องนี้ได้แม้ผู้ดูแลออฟไลน์", 14, theme.Muted), password, feedback, actions);
        Opened += (_, _) => password.Focus();
    }

    private void ShowSettings()
    {
        var name = theme.Input("ชื่อแสดงของเครื่อง", "เช่น เครื่องหน้าห้อง");
        name.Text = initial.StationName ?? "";
        name.MaxLength = StationEnrollment.MaxStationNameLength;
        var room = theme.Input("ชื่อห้องเรียน", "กรอกชื่อห้องตามที่ผู้ดูแลตั้งไว้");
        room.Text = currentRoom ?? "";
        room.MaxLength = LanDiscovery.MaxRoomNameLength;
        var change = new Avalonia.Controls.CheckBox { Content = "เปลี่ยนห้องที่เครื่องนี้เชื่อมต่อ", IsChecked = initial.PendingPairing is not null };
        room.IsEnabled = change.IsChecked == true;
        change.IsCheckedChanged += (_, _) =>
        {
            room.IsEnabled = change.IsChecked == true;
            if (room.IsEnabled) { room.Focus(); room.SelectAll(); }
        };
        var feedback = theme.Text("", 14, theme.Warn);
        feedback.IsVisible = false;
        var cancel = theme.Action("ยกเลิก", "close-circle");
        var apply = theme.Action("บันทึก", "check-circle", true);
        apply.IsDefault = true;
        cancel.Click += (_, _) => Close();
        apply.Click += async (_, _) =>
        {
            string? nameValue = StationEnrollment.StationName(name.Text);
            var roomValue = LanDiscovery.PairingRoomName(room.Text);
            if (nameValue is null && !string.IsNullOrWhiteSpace(name.Text)) { Error("ตรวจชื่อเครื่องและอักขระที่กรอก"); return; }
            if (change.IsChecked == true && roomValue is null) { Error("กรอกชื่อห้องตามที่ผู้ดูแลตั้งไว้"); return; }
            var move = change.IsChecked == true && !string.Equals(roomValue, currentRoom, StringComparison.OrdinalIgnoreCase);
            var updated = move ? StudentConfiguration.ForRoom(initial, roomValue!, nameValue)
                : initial with { StationName = nameValue, RoomName = currentRoom };
            apply.IsEnabled = cancel.IsEnabled = false;
            try
            {
                if (await save(updated) is { } problem) Error(problem);
                else Close();
            }
            finally { apply.IsEnabled = cancel.IsEnabled = true; }
        };
        var actions = Row(8, cancel, apply);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var shownName = theme.Text(administratorStationName is null ? "" : $"ชื่อที่ผู้ดูแลกำหนด · {administratorStationName}", 13, theme.Muted);
        shownName.IsVisible = administratorStationName is not null;
        Page("ตั้งค่าเครื่องผู้ใช้", theme.Text(initial.DeviceId is { } device
                ? $"รหัสจับคู่ {device.ToUpperInvariant()}" : "รอรหัสจับคู่จากผู้ดูแล", 14, theme.Muted),
            Field("ชื่อแสดงของเครื่อง", name), shownName, change, Field("ชื่อห้องเรียน", room),
            theme.Text("เมื่อเปลี่ยนห้อง เครื่องจะออกจากห้องเดิมและส่งคำขอให้ผู้ดูแลห้องใหม่เมื่อพบห้องบน LAN", 13, theme.Muted),
            feedback, actions);
        name.Focus();
        void Error(string problem) { feedback.Text = problem; feedback.IsVisible = true; }
    }

    private Control Field(string label, TextBox input) => Column(4, theme.Text(label, 14, bold: true), input);

    private void Page(string header, params Control[] items) =>
        Content = Box(theme.Canvas, Column(12, [theme.Text(header, 24, bold: true), .. items]), padding: new Thickness(24));
}
