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
        var profile = Installer.ReadInstalledStudentConfiguration();
        if (profile is not { PendingPairing: null, CertificateSha256: { } pin } ||
            !TlsPin.Valid(pin) || new Uri(profile.Origin).Scheme != "https") return 2;
        using var api = new ClassroomApi(profile.Origin, pin) { Token = $"{profile.DeviceId}.{profile.DeviceKey}" };
        var journal = new RuntimeJournal("Student", "updater");
        bool success;
        string detail;
        try
        {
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
                var warning = await Installer.Update("student", release, _ => { }, remoteStudent: true).ConfigureAwait(false);
                success = true;
                detail = $"อัปเดตเป็น v{release.PublicVersion} แล้ว" + (warning is null ? "" : $" · {warning}");
            }
        }
        catch (Exception error)
        {
            journal.Write("lan_update_failed", error: error);
            success = false;
            detail = error is InvalidOperationException or InvalidDataException ? error.Message :
                "อัปเดตผ่าน LAN ไม่สำเร็จ ตรวจการเชื่อมต่อ พื้นที่ และบันทึกของเครื่องผู้ใช้";
        }
        var report = new TaskReport(command, success, detail.Length <= 180 ? detail : detail[..180]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await api.Post("api/station/tools/report", report, timeout.Token).ConfigureAwait(false);
                break;
            }
            catch (HttpRequestException error) when (error.StatusCode is null)
            {
                if (attempt < 2) await Task.Delay(600).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { break; }
        }
        return success ? 0 : 1;
    }
}
