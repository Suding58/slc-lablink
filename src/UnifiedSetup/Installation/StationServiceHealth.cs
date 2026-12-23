using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using static Classroom.Client.StationPackage;

namespace ClassroomSetupPreview;

internal static class StationServiceHealth
{
    private const string Repair = "เปิดตัวติดตั้ง เลือกซ่อมแซม → ผู้ใช้";

    // Check the local service before downloading or stopping the current application.
    // Connecting just to probe it would consume the single pipe and start a transfer.
    internal static Task EnsureReady() => EnsureReady(Root, Pipe, Service, 15000);

    internal static async Task EnsureReady(string root, string pipeName, string serviceName, int waitMilliseconds)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var service = new ServiceController(serviceName);
        var deadline = Environment.TickCount64 + waitMilliseconds;
        while (true)
        {
            ServiceControllerStatus? status = null;
            try
            {
                service.Refresh();
                status = service.Status;
            }
            catch (InvalidOperationException error) when (error.InnerException is Win32Exception { NativeErrorCode: 1060 })
            {
                throw new InvalidOperationException($"ไม่พบ SLC LabLink Update Service · {Repair}", error);
            }
            catch (InvalidOperationException error) when (error.InnerException is Win32Exception { NativeErrorCode: 5 })
            {
                // Some policies deny service queries but still allow the authorized pipe.
            }
            bool busy = File.Exists(Path.Combine(root, "transaction"));
            if (!busy && status is not (ServiceControllerStatus.StartPending or ServiceControllerStatus.StopPending))
            {
                if (status == ServiceControllerStatus.Stopped)
                    throw new InvalidOperationException("SLC LabLink Update Service หยุดอยู่ · เปิด services.msc บนเครื่องผู้ใช้แล้วเริ่มบริการ");
                if (status == ServiceControllerStatus.Paused)
                    throw new InvalidOperationException("SLC LabLink Update Service ถูกพัก · เปิด services.msc แล้วสั่งทำงานต่อ");
                CheckAccount(root, identity.User);
                if (WaitNamedPipeW(@"\\.\pipe\" + pipeName, 1)) return;
                int code = Marshal.GetLastWin32Error();
                if (code == 5)
                    throw new InvalidOperationException("Windows ปฏิเสธการเข้าถึง Update Service · ตรวจสิทธิ์บัญชี Windows (รหัส 5)");
                busy = code is 121 or 231;
            }
            if (Environment.TickCount64 >= deadline)
                throw new InvalidOperationException(busy
                    ? "Update Service มีงานค้างหรือมีอีกเซสชันกำลังอัปเดต · รอให้งานเดิมจบแล้วลองอีกครั้ง"
                    : $"Update Service ยังไม่พร้อมรับงานหลังรอ 15 วินาที · {Repair}");
            await Task.Delay(300).ConfigureAwait(false);
        }
    }

    internal static void CheckAccount(string root, SecurityIdentifier? current)
    {
        SecurityIdentifier registered;
        try { registered = new SecurityIdentifier(File.ReadAllText(Path.Combine(root, "account.sid")).Trim()); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new InvalidOperationException($"อ่านข้อมูลบัญชี Update Service ไม่ได้ · {Repair}", error);
        }
        if (current is null || !registered.Equals(current))
            throw new InvalidOperationException("บัญชี Windows ไม่ตรงกับที่ลงทะเบียน Update Service · อัปเดตจากบัญชีที่ติดตั้งไว้");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool WaitNamedPipeW(string name, uint timeout);
}
