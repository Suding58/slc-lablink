using System.ComponentModel;
using System.Net;
using Classroom.Client;

namespace ClassroomSetupPreview;

internal static class StationLanUpdate
{
    internal static int Run(Guid command, string build)
    {
        using var onlyOne = new Mutex(false, @"Local\SLC.LabLink.StationUpdate");
        try { if (!onlyOne.WaitOne(0)) return 3; }
        catch (AbandonedMutexException) { }
        try
        {
            // Complete the Windows mutex on the owning thread.
            return Execute(command, build).GetAwaiter().GetResult();
        }
        finally { onlyOne.ReleaseMutex(); }
    }

    private static async Task<int> Execute(Guid command, string build)
    {
        var journal = new RuntimeJournal("Student", "updater");
        var profile = Installer.ReadInstalledStudentConfiguration();
        if (profile is not { PendingPairing: null, CertificateSha256: { } pin } ||
            !TlsPin.Valid(pin) || new Uri(profile.Origin).Scheme != "https")
        {
            journal.Write("lan_update_failed", reason: "ไม่พบข้อมูลการจับคู่ HTTPS ที่ใช้สำหรับอัปเดต");
            return 2;
        }
        using var api = new ClassroomApi(profile.Origin, pin) { Token = $"{profile.DeviceId}.{profile.DeviceKey}" };
        int progress = 0;
        bool success;
        string detail;
        try
        {
            // Older launchers can start the worker with the installed app as its working directory.
            Directory.SetCurrentDirectory(Path.GetTempPath());
            var current = Installer.InstalledVersion("student");
            if (current is not null && new Version(current.ToString(3)) == Version.Parse(build))
            {
                success = true;
                detail = "ติดตั้งรุ่นที่ขออยู่แล้ว";
            }
            else
            {
                var release = await Installer.CheckRelease("student").ConfigureAwait(false);
                if (release?.Version != build) throw new InvalidOperationException("ชุดอัปเดตบนเครื่องผู้ดูแลเปลี่ยนแล้ว กรุณาสั่งอัปเดตใหม่");
                progress = 5;
                var warning = await Installer.Update("student", release, step => progress = step.Percent,
                    remoteStudent: true).ConfigureAwait(false);
                success = true;
                detail = $"อัปเดตโปรแกรมและบริการเป็น v{release.PublicVersion} แล้ว" + (warning is null ? "" : $" · {warning}");
            }
        }
        catch (Exception error)
        {
            var cause = error;
            while (cause is IOException and not HttpIOException &&
                (cause.HResult & unchecked((int)0xffff0000)) != unchecked((int)0x80070000) &&
                cause.InnerException is { } inner)
                cause = inner;
            journal.Write("lan_update_failed", error: cause is InvalidOperationException { InnerException: { } source } ? source : cause,
                reason: $"{Stage(progress)} ({progress}%) · {error.Message}");
            success = false;
            detail = FailureDetail(cause, progress);
        }
        var report = new TaskReport(command, success, detail.Length <= 180 ? detail : detail[..180]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await api.Post("api/station/tools/report", report, timeout.Token).ConfigureAwait(false);
                break;
            }
            catch (HttpRequestException error) when (error.StatusCode is null && attempt < 3)
            {
                await Task.Delay(600).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
            {
                journal.Write("lan_update_report_failed", error: error, reason: $"{detail} · {error.Message}");
                break;
            }
        }
        return success ? 0 : 1;
    }

    private static string FailureDetail(Exception error, int progress)
    {
        var win32Code = error switch
        {
            Win32Exception native => native.NativeErrorCode,
            IOException or UnauthorizedAccessException when (error.HResult & unchecked((int)0xffff0000)) == unchecked((int)0x80070000)
                => error.HResult & 0xffff,
            _ => 0
        };
        var reason = error switch
        {
            InvalidOperationException or InvalidDataException => error.Message,
            HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
                "เครื่องผู้ดูแลปฏิเสธสิทธิ์ดาวน์โหลด ตรวจว่าการจับคู่เครื่องนี้ยังใช้งานได้",
            HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Conflict } =>
                "ไม่พบชุดอัปเดตที่ขอหรือชุดอัปเดตเปลี่ยนไป กรุณาสั่งอัปเดตใหม่",
            HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
                "ตรวจสอบ HTTPS ของเครื่องผู้ดูแลไม่ผ่าน ตรวจการจับคู่และเวลา Windows",
            OperationCanceledException or TimeoutException when progress == 89 =>
                "Update Service บนเครื่องผู้ใช้ตอบกลับช้า · ตรวจสถานะบริการและบันทึกอัปเดต",
            OperationCanceledException => "การติดต่อเครื่องผู้ดูแลเกินเวลาที่กำหนด กรุณาตรวจการเชื่อมต่อ LAN",
            HttpRequestException { StatusCode: { } status } => $"เครื่องผู้ดูแลตอบ HTTP {(int)status}",
            HttpRequestException or HttpIOException => "รับข้อมูลจากเครื่องผู้ดูแลไม่ครบ กรุณาตรวจการเชื่อมต่อ LAN",
            _ when win32Code is 32 or 33 => "มีโปรแกรมอื่นหรือเซสชัน Windows เปิดไฟล์ของ SLC LabLink ค้างอยู่",
            _ when win32Code is 39 or 112 => "พื้นที่จัดเก็บของเครื่องผู้ใช้เต็ม",
            _ when win32Code == 5 && progress is >= 61 and < 73 =>
                "Windows ไม่อนุญาตให้ย้ายโฟลเดอร์ ตรวจไฟล์ที่เปิดค้างและสิทธิ์ของบัญชี Windows",
            _ when win32Code is 5 or 740 || error is UnauthorizedAccessException =>
                "Windows ไม่อนุญาตให้แก้ไขไฟล์หรือเปิดโปรแกรม ตรวจสิทธิ์แล้วซ่อมแซมการติดตั้ง",
            _ => "ตรวจบันทึกอัปเดตที่เครื่องผู้ใช้เพื่อดูรายละเอียด"
        };
        return $"{Stage(progress)}ไม่สำเร็จ · {reason}";
    }

    private static string Stage(int progress) => progress switch
    {
        >= 97 => "บันทึกข้อมูลโปรแกรม",
        >= 91 => "จัดการไฟล์โปรแกรมรุ่นเก่า",
        >= 89 => "อัปเดตบริการ Windows",
        >= 87 => "ตรวจทางลัดโปรแกรม",
        >= 73 => "ทดสอบเปิดโปรแกรมและตรวจการเริ่มอัตโนมัติ",
        >= 61 => "เปลี่ยนไฟล์โปรแกรม",
        >= 46 => "ตรวจและแตกไฟล์อัปเดต",
        >= 8 => "ดาวน์โหลดชุดอัปเดต",
        >= 5 => "ตรวจความพร้อมของเครื่อง",
        _ => "ตรวจรุ่นอัปเดต"
    };
}
