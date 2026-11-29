using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Classroom.Client;

namespace ClassroomSetupPreview;

internal sealed partial class SetupWindow
{
    private readonly List<string> installLog = [];
    private int installPercent;
    private string installMessage = "";
    private ProgressBar? installBar;
    private TextBlock? installPercentLabel;
    private TextBlock? installTaskLabel;
    private ScrollViewer? installLogView;
    private Window? installLogWindow;
    private ScrollViewer? installLogWindowView;
    private static readonly TimeSpan SlowProgress = TimeSpan.FromSeconds(45);
    private readonly Stopwatch installClock = new();
    private DispatcherTimer? installTicker;
    private TextBlock? installTiming;
    private Control? installDelayWarning;
    private TimeSpan stageStartedAt, lastActivityAt;
    private SetupFailure? installFailure;
    private string failedStep = "";
    private int failedPercent;

    private void RefreshInstallTiming()
    {
        var elapsed = installClock.Elapsed;
        if (installTiming is { } timing)
            timing.Text = $"เวลารวม {Duration(elapsed)}   ·   ขั้นตอนนี้ {Duration(elapsed - stageStartedAt)}";
        if (installDelayWarning is { } warning)
            warning.IsVisible = installClock.IsRunning && elapsed - lastActivityAt >= SlowProgress;
    }

    private static string Duration(TimeSpan duration) => $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";

    private void RecordInstallFailure(Exception error)
    {
        failedStep = DiagnosticStep(installPercent);
        failedPercent = installPercent;
        installFailure = SetupFailure.From(error);
    }

    private string DiagnosticStep(int progress) => IsRecovering ? "กู้คืนโปรแกรมรุ่นเดิม" : progress switch
    {
        < 8 => "ตรวจความพร้อมและเริ่มงาน",
        < 45 => "เตรียมหรือดาวน์โหลดไฟล์",
        < 65 => "เปลี่ยนไฟล์และบันทึกการตั้งค่า",
        < 90 => "ทดสอบเปิดโปรแกรมและเตรียมส่วนประกอบ",
        _ => "เก็บกวาดและบันทึกการติดตั้ง"
    };

    private string BuildInstallReport(SetupFailure failure)
    {
        var type = failure.Type;
        var native = failure.WindowsError is int code ? $"\nWindows {code} · {new Win32Exception(code).Message}" : "";
        // The raw log and exception messages can contain configuration values.
        return $"{ProductIdentity.Setup} v{Installer.BundleVersion}\n" +
            $"งาน {StepName(Step.Installing)} · {RoleName}\nขั้นตอน {failedStep} ({failedPercent}%)\n" +
            $"เวลารวม {Duration(installClock.Elapsed)}\nข้อผิดพลาด {type} (0x{failure.HResult:X8}){native}";
    }

    private async void CopyInstallReport()
    {
        if (installFailure is not { } failure) return;
        try
        {
            if (Clipboard is not { } clipboard) return;
            await clipboard.SetTextAsync(BuildInstallReport(failure));
            Status("คัดลอกรายงานแล้ว", false);
        }
        catch (Exception) { Status("คัดลอกรายงานไม่ได้ กรุณาลองอีกครั้ง", true); }
    }

    private void ResetInstallProgress()
    {
        installPercent = 0;
        installMessage = "";
        installFailure = null;
        installLog.Clear();
        stageStartedAt = lastActivityAt = TimeSpan.Zero;
        installClock.Restart();
        installTicker ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => RefreshInstallTiming());
        installTicker.Start();
        ApplyInstallProgress(new(0, "กำลังเริ่มดำเนินการ"));
    }

    private void ApplyInstallProgress(InstallProgress progress)
    {
        var elapsed = installClock.Elapsed;
        if (progress.Percent > installPercent) lastActivityAt = elapsed;
        if (progress.Message is { } next && next != installMessage)
            stageStartedAt = lastActivityAt = elapsed;
        installPercent = Math.Max(installPercent, Math.Clamp(progress.Percent, 0, 100));
        RefreshInstallTiming();
        if (installBar is not null) installBar.Value = installPercent;
        if (installPercentLabel is not null) installPercentLabel.Text = $"{installPercent}%";
        if (progress.Message is not { } message) return;
        installMessage = message;
        installLog.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
        if (installTaskLabel is not null) installTaskLabel.Text = message;
        RefreshLog(installLogView);
        RefreshLog(installLogWindowView);
    }

    private Control InstallingPage()
    {
        installBar = new ProgressBar { Name = "InstallProgressBar", Minimum = 0, Maximum = 100, Value = installPercent,
            Height = 12, Foreground = Paint(Accent) };
        installPercentLabel = Label($"{installPercent}%", 16, Ink, FontWeight.SemiBold);
        installTaskLabel = Label(operationError ?? installMessage, 15, operationError is null ? Ink : ErrorColor);
        installTiming = Label("", 14, Muted);
        var alertColor = dark ? "#FFD897" : "#87550B";
        installDelayWarning = Panel(Soft, Split(
            Row(8, SolarIcon("info-circle", alertColor, 18), Label("ขั้นตอนนี้ใช้เวลานานกว่าปกติ", 14, alertColor)),
            MakeButton("เปิด Log", "clipboard", ShowInstallLog)), 11, new Thickness(10, 5), Line);
        installLogView = LogView(142);
        RefreshInstallTiming();
        return Section("ความคืบหน้า", Column(8,
            Split(Row(10, RoleEmblem(), Label(RoleName, 20, Ink, FontWeight.SemiBold)), installPercentLabel),
            installBar, installTaskLabel, installTiming, installDelayWarning,
            Label("บันทึกการทำงาน", 14, Muted, FontWeight.SemiBold),
            Panel(Soft, installLogView, 11, new Thickness(11), Line)));
    }

    private ScrollViewer LogView(double height)
    {
        var text = new SelectableTextBlock
        {
            FontFamily = Niramit, FontSize = 13, Foreground = Paint(Ink), TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(0, 2)
        };
        var view = new ScrollViewer { Height = height, Content = text };
        RefreshLog(view);
        return view;
    }

    private void RefreshLog(ScrollViewer? view)
    {
        if (view?.Content is not SelectableTextBlock text) return;
        text.Text = string.Join(Environment.NewLine, installLog);
        Dispatcher.UIThread.Post(view.ScrollToEnd, DispatcherPriority.Background);
    }

    private void ShowInstallLog()
    {
        if (installLogWindow is { } open) { open.Activate(); return; }
        installLogWindowView = LogView(284);
        RenderOptions.SetTextRenderingMode(installLogWindowView, TextRenderingMode.Antialias);
        installLogWindow = new Window
        {
            Title = $"{ProductIdentity.Name} | Log การติดตั้ง", Icon = Icon,
            Width = 630, SizeToContent = SizeToContent.Height, CanResize = false,
            FontFamily = Niramit, RequestedThemeVariant = RequestedThemeVariant,
            Background = Paint(CanvasColor), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = Panel(Surface, installLogWindowView, 0, new Thickness(18))
        };
        installLogWindow.Closed += (_, _) =>
        {
            installLogWindow = null;
            installLogWindowView = null;
        };
        installLogWindow.Show(this);
    }

    private async void FinishInstallation()
    {
        if (busy) return;
        if (startStudentAfterSetup)
        {
            startStudentAfterSetup = false;
            busy = true;
            try { await StudentOperations.StartInstalled(); }
            catch (Exception error)
            {
                startStudentAfterSetup = true;
                studentStartFailed = true;
                RecordInstallFailure(error);
                var message = "ติดตั้งเสร็จแล้ว แต่เปิดโปรแกรมบนเครื่องผู้ใช้ไม่สำเร็จ · " + error.Message;
                ApplyInstallProgress(new(100, message));
                RenderPage();
                Status(message, true);
                return;
            }
            finally { busy = false; }
        }
        else if (IsTeacher && startTeacherAfterSetup)
        {
            try { Installer.StartInstalledTeacher(); }
            catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                RecordInstallFailure(error);
                var message = "ติดตั้งเสร็จแล้ว แต่เปิดโปรแกรมบนเครื่องผู้ดูแลไม่สำเร็จ · " + error.Message;
                ApplyInstallProgress(new(100, message));
                RenderPage();
                Status(message, true);
                return;
            }
        }
        Close();
    }
}
