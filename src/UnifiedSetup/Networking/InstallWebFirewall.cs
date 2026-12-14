using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using Classroom.Client;
using Microsoft.Win32;

namespace ClassroomSetupPreview;

internal static partial class Installer
{
    private const string FirewallService = "SLCLabLinkFirewall";
    private const string FirewallRegistration = @"SYSTEM\CurrentControlSet\Services\" + FirewallService;

    internal static void InstallStudentDiscoveryRule()
    {
        RequireAdmin();
        var executable = ExecutableFor("student", App(StudentRoot));
        EnsureInstallPathIsLocal(executable);
        DiscoveryFirewall.AllowInstalled(executable);
    }

    internal static string InstallStudentFirewall(AgentConfig? profile, string policyUserSid)
    {
        RequireAdmin();
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SLC LabLink Firewall");
        var config = Path.Combine(folder, "firewall.json");
        var executable = Path.Combine(folder, "SLC LabLink Web Filter.exe");
        var previousExecutable = Path.Combine(folder, "SLC LabLink Firewall.exe");
        var pending = profile?.PendingPairing is not null;
        EnsureInstallPathIsLocal(executable);
        EnsureInstallPathIsLocal(config);
        if (!pending)
        {
            if (profile is null && !File.Exists(config)) return "ยังไม่มีข้อมูลจับคู่สำหรับเปิดบริการ SLC";
            profile = Config.ValidateStationProfile(profile ?? Config.Read([config], "firewall.json"));
            if (!Uri.TryCreate(profile.Origin, UriKind.Absolute, out var origin) || origin.Scheme != "https")
                throw new InvalidDataException("บริการ Firewall ต้องใช้การจับคู่ HTTPS ของเครื่องผู้ใช้");
        }
        using var registered = Registry.LocalMachine.OpenSubKey(FirewallRegistration);
        var registeredPath = registered?.GetValue("ImagePath")?.ToString()?.Trim('"');
        if (registered is not null && !string.Equals(registeredPath, executable, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(registeredPath, previousExecutable, StringComparison.OrdinalIgnoreCase))
            throw new IOException("ชื่อบริการ Firewall ถูกใช้โดยโปรแกรมอื่น");
        using var service = new ServiceController(FirewallService);
        if (registered is not null && service.Status != ServiceControllerStatus.Stopped)
        {
            if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
        }
        if (pending)
        {
            // Enrollment runs in the interactive account. The elevated service is provisioned only from an installed,
            // approved profile during an administrator's setup or repair.
            if (registered is not null) Run(SystemFile("sc.exe"), ["delete", FirewallService]);
            if (File.Exists(config)) File.Delete(config);
            return "รอจับคู่ · หลังผู้ดูแลอนุมัติ ให้เปิดตัวติดตั้งแล้วเลือกซ่อมแซมเพื่อเปิดบริการ SLC";
        }
        ProtectFirewallFiles(folder);

        var temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            WriteSupportTool(FirewallBundlePath, temporary);
            File.Move(temporary, executable, overwrite: true);
            WriteJson(config, new AgentConfig(profile!.Origin, profile.DeviceId, profile.DeviceKey,
                CertificateSha256: profile.CertificateSha256, PolicyUserSid: policyUserSid));
            Run(SystemFile("sc.exe"), [registered is null ? "create" : "config", FirewallService,
                "binPath=", $"\"{executable}\"", "type=", "own", "start=", "auto", "obj=", "LocalSystem",
                "DisplayName=", "SLC LabLink Web Filter"]);
            using var settings = Registry.LocalMachine.OpenSubKey(FirewallRegistration);
            var account = settings?.GetValue("ObjectName") as string;
            if (!string.Equals(account, "LocalSystem", StringComparison.OrdinalIgnoreCase) ||
                settings?.GetValue("Start") is not 2)
                throw new InvalidOperationException("Windows ไม่ได้ยืนยันการตั้งค่าบริการ SLC เป็น LocalSystem และเริ่มอัตโนมัติ");
            service.Refresh();
            service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
            if (File.Exists(previousExecutable)) File.Delete(previousExecutable);
            return "บริการ SLC ทำงานเป็น LocalSystem และตั้งให้เริ่มอัตโนมัติแล้ว";
        }
        finally { File.Delete(temporary); }
    }

    private static void ProtectFirewallFiles(string folder)
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm("D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)");
        security.SetOwner(administrators);
        var directory = Directory.CreateDirectory(folder);
        directory.SetAccessControl(security);

        var lease = Path.Combine(folder, "firewall-lease.json");
        EnsureInstallPathIsLocal(lease);
        if (!File.Exists(lease)) return;
        var fileSecurity = new FileSecurity();
        fileSecurity.SetSecurityDescriptorSddlForm("D:P(A;;FA;;;SY)(A;;FA;;;BA)");
        fileSecurity.SetOwner(administrators);
        new FileInfo(lease).SetAccessControl(fileSecurity);
    }
}
