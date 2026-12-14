using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Classroom.Client;

namespace ClassroomSetupPreview;

internal sealed partial class SetupWindow
{
    private SetupCheck[]? readinessChecks;
    private string? readinessError;
    private int readinessRequest;
    private Task<SetupCheck[]>? pendingReadiness;
    private (string Role, bool Repair)? pendingSettings;
    private bool readinessPassed => readinessChecks is { Length: > 0 } checks && checks.All(check => check.Passed);

    private Control PreflightPage() => ReadinessPage();

    private Control RepairPage()
    {
        var readiness = ReadinessPage();
        var description = IsTeacher
            ? "แทนที่ไฟล์ของโปรแกรมบนเครื่องผู้ดูแลและเซิร์ฟเวอร์ โดยเก็บการตั้งค่าเครือข่าย บัญชี และข้อมูลห้องไว้"
            : "คืนไฟล์โปรแกรมและตัวเริ่มอัตโนมัติ โดยเก็บรหัสเครื่อง ที่อยู่เครื่องผู้ดูแล และข้อมูลเดิมไว้";
        return Column(12, readiness, Callout("shield-check", "สิ่งที่จะซ่อมแซม", description));
    }

    private Control ReadinessPage()
    {
        if (readinessChecks is null && readinessError is null)
            return Section("กำลังตรวจความพร้อม", new ProgressBar { IsIndeterminate = true });

        var table = Column(0);
        if (readinessError is { } error)
            table.Children.Add(Label(error, 14, ErrorColor));
        foreach (var check in readinessChecks ?? [])
        {
            var detail = Column(2, Label(check.Name, 15, Ink, FontWeight.Medium),
                Label(check.Detail, 14, check.Passed ? Muted : ErrorColor));
            var badge = check.Passed ? Emblem("check", Success, GreenFill, 31, 16) :
                Emblem("info-circle", ErrorColor, Soft, 31, 17);
            table.Children.Add(Panel(Surface, Split(detail, badge), padding: new Thickness(0, 8),
                edge: Line, borderThickness: new Thickness(0, 1, 0, 0)));
        }
        var recheck = MakeButton("ตรวจอีกครั้ง", "refresh", CheckReadiness);
        return Section("ผลการตรวจ", Column(9, table, recheck));
    }

    private async void CheckReadiness()
    {
        var requestedStep = step;
        var request = ++readinessRequest;
        var settings = (Role: InstallRole, Repair: IsRepairing);
        readinessChecks = null;
        readinessError = null;
        RenderPage();
        if (pendingReadiness is null || pendingReadiness.IsCompleted || pendingSettings != settings)
        {
            pendingSettings = settings;
            pendingReadiness = Task.Run(() =>
            {
                var checks = Installer.CheckReadiness(settings.Role, null, settings.Role == "teacher" && !settings.Repair,
                    checkInstallerElevation: true);
                if (!settings.Repair) return checks;
                var problem = Installer.RepairProblem(settings.Role);
                return [new SetupCheck("ค่าติดตั้งเดิม", problem is null, problem ?? "พบค่าประจำเครื่องสำหรับซ่อมแซม"), .. checks];
            });
        }

        SetupCheck[]? results = null;
        string? message = null;
        try
        {
            results = await pendingReadiness.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (TimeoutException)
        {
            message = "Windows ใช้เวลาตรวจความพร้อมนานกว่าปกติ กดย้อนกลับหรือกดตรวจอีกครั้งได้";
        }
        catch (Exception error)
        {
            message = error.Message;
        }

        if (step != requestedStep || readinessRequest != request) return;
        readinessChecks = results;
        readinessError = message;
        RenderPage();
    }

    private Control RepairDonePage()
    {
        var summary = IsTeacher ? $"เปิด {ProductIdentity.TeacherDisplayName} จาก Start Menu เพื่อใช้ห้องเดิม" :
            $"ตั้งให้ {ProductIdentity.Name} เปิดอัตโนมัติแล้ว ใช้ค่าเครื่องเดิม";
        return WithInstalledTeacherLink(Section("โปรแกรมพร้อมใช้งาน",
            Row(10, Emblem("check-circle", Success, GreenFill, 42, 25), Label(summary, 16, Ink))));
    }
}
