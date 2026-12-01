using Avalonia.Controls;
using Avalonia.Media;
using Classroom.Client;

namespace ClassroomSetupPreview;

internal sealed partial class SetupWindow
{
    private enum UpdateCheck { Unknown, Checking, Available, Latest, Unreachable }
    private UpdateCheck updateCheck;
    private LanRelease? release;
    private string? updateError;

    private void ChangeMode(SetupMode target)
    {
        mode = target;
        role = null;
        updateCheck = UpdateCheck.Unknown;
        release = null;
        GoTo(Step.Role);
    }

    private Control UpdatePage()
    {
        string name = IsTeacher ? "teacher" : "student";
        var installed = Installer.InstalledVersion(name);
        var package = Column(0, SummaryRow("โปรแกรม", RoleName),
            SummaryRow("รุ่นบนเครื่อง", Installer.InstalledDisplayVersion(name)?.ToString(3) ?? $"ยังไม่ได้ติดตั้ง {ProductIdentity.Name}"),
            SummaryRow("รุ่นในตัวติดตั้ง", $"v{Installer.BundleVersion}"),
            SummaryRow("รุ่นที่พร้อมอัปเดตผ่าน LAN", release?.PublicVersion ?? "—"));
        var check = MakeButton("ตรวจสอบอัปเดต", "refresh", async () =>
        {
            updateCheck = UpdateCheck.Checking;
            release = null;
            RenderPage();
            try
            {
                release = await Installer.CheckRelease(name);
                updateCheck = release is null ? UpdateCheck.Latest : UpdateCheck.Available;
            }
            catch (Exception error)
            {
                updateCheck = UpdateCheck.Unreachable;
                updateError = error.Message;
            }
            if (step == Step.Update && name == (IsTeacher ? "teacher" : "student")) RenderPage();
        });
        check.IsEnabled = installed is not null && updateCheck != UpdateCheck.Checking;
        var status = updateCheck switch
        {
            UpdateCheck.Checking => Callout("refresh", "กำลังตรวจสอบอัปเดต", $"กำลังติดต่อเซิร์ฟเวอร์ {ProductIdentity.Name} บน LAN"),
            UpdateCheck.Available => Callout("shield-check", "พบรุ่นใหม่", "ลบไฟล์โปรแกรมรุ่นเดิมหลังรุ่นใหม่เปิดสำเร็จ และเก็บการตั้งค่าเดิมของเครื่อง"),
            UpdateCheck.Latest => Callout("check-circle", "ยังไม่มีรุ่นใหม่", "ใช้โปรแกรมรุ่นเดิมต่อได้"),
            UpdateCheck.Unreachable => Callout("info-circle", "ตรวจอัปเดตไม่สำเร็จ", updateError ?? "ตรวจการเชื่อมต่อ LAN แล้วลองอีกครั้ง"),
            _ when Installer.MatchesBundleVersion(installed) => Callout("check-circle", $"ติดตั้ง v{Installer.BundleVersion} อยู่แล้ว",
                "ตรวจสอบผ่าน LAN ได้หากต้องการดูว่าห้องเรียนมีรุ่นที่ใหม่กว่า"),
            _ => Callout("link", "แหล่งอัปเดต", $"เซิร์ฟเวอร์ {ProductIdentity.Name} บน LAN ของห้องเรียน")
        };
        Control controls = check;
        if (IsTeacher && Installer.IsAdmin && installed is not null)
        {
            var publish = MakeButton("เผยแพร่ชุดอัปเดตจากไฟล์นี้", "download-square", async () =>
            {
                try
                {
                    await Task.Run(Installer.PublishInstalledReleases);
                    Status("เผยแพร่ชุดอัปเดตบนเซิร์ฟเวอร์ของห้องแล้ว", false);
                }
                catch (Exception error) { Status(error.Message, true); }
            });
            controls = Row(8, check, publish);
        }
        return Column(12, Section("ข้อมูลรุ่นโปรแกรม", Column(10, package, controls)), status);
    }

    private Control UpdateDonePage()
        => WithInstalledTeacherLink(Section("โปรแกรมพร้อมใช้งาน", Column(13,
            Row(10, Emblem("check-circle", Success, GreenFill, 42, 25),
                Label($"รุ่น {release?.PublicVersion}", 21, Ink, FontWeight.SemiBold)),
            Label(IsTeacher ? $"เปิด {ProductIdentity.TeacherDisplayName} จาก Start Menu เพื่อเริ่มเซิร์ฟเวอร์ด้วยค่าห้องเดิม" : "เก็บชื่อเครื่อง ที่อยู่เครื่องผู้ดูแล และการเริ่มทำงานอัตโนมัติ", 15, Muted))));

    private Control StudentLifecyclePage()
    {
        var hasPassword = StationSettingsPassword.IsConfigured;
        var password = Input("รหัสตั้งค่าเครื่อง", hasPassword ? "เว้นว่างเพื่อใช้รหัสเดิม" : "อย่างน้อย 8 ตัวอักษร",
            studentSettingsPassword, value => studentSettingsPassword = value);
        var confirmation = Input("ยืนยันรหัสตั้งค่า", "กรอกรหัสอีกครั้ง", studentSettingsConfirmation,
            value => studentSettingsConfirmation = value);
        password.PasswordChar = confirmation.PasswordChar = '●';
        password.MaxLength = confirmation.MaxLength = 128;
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 12 };
        Put(fields, Field("รหัสตั้งค่าเครื่อง", password), 0, 0);
        Put(fields, Field("ยืนยันรหัสตั้งค่า", confirmation), 1, 0);
        return Column(12, Section("การทำงานบนเครื่องผู้ใช้",
            Column(0, SummaryRow("เข้า Windows", $"เปิด {ProductIdentity.Name} บนเครื่องผู้ใช้โดยอัตโนมัติ"),
                SummaryRow("เปิดโปรแกรมใหม่", "เริ่มใหม่เมื่อโปรแกรมหยุดหรือถูก End task"))),
            Section("รหัสสำหรับ Ctrl+Alt+F11", Column(5, fields, Label(hasPassword
                ? "เว้นทั้งสองช่องเพื่อใช้รหัสเดิม"
                : "เปลี่ยนรหัสเริ่มต้นได้ก่อนติดตั้ง ใช้ปลดล็อกหน้าตั้งค่าแม้ผู้ดูแลออฟไลน์", 13, Muted))));
    }
}
