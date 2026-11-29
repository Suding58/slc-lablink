using System.ServiceProcess;
using Classroom.Client;
using Microsoft.Win32;

namespace ClassroomSetupPreview;

internal static partial class Installer
{
    private const string FirewallService = "SLCLabLinkFirewall";

    internal static void InstallStudentDiscoveryRule()
    {
        RequireAdmin();
        var executable = ExecutableFor("student", App(StudentRoot));
        EnsureInstallPathIsLocal(executable);
        DiscoveryFirewall.AllowInstalled(executable);
    }

    internal static void InstallStudentFirewall(AgentConfig? profile)
    {
        RequireAdmin();
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SLC LabLink Firewall");
        var config = Path.Combine(folder, "firewall.json");
        var executable = Path.Combine(folder, "SLC LabLink Firewall.exe");
        var pending = profile?.PendingPairing is not null;
        if (profile is null && !File.Exists(config)) return;
        if (!pending && profile is not null && (profile.DeviceId is null || profile.DeviceKey is null ||
            !Uri.TryCreate(profile.Origin, UriKind.Absolute, out var origin) || origin.Scheme != "https"))
            throw new InvalidDataException("บริการ Firewall ต้องใช้การจับคู่ HTTPS ของเครื่องผู้ใช้");
        EnsureInstallPathIsLocal(executable);
        EnsureInstallPathIsLocal(config);
        using var registered = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + FirewallService);
        if (registered is not null &&
            !string.Equals(registered.GetValue("ImagePath")?.ToString()?.Trim('"'), executable, StringComparison.OrdinalIgnoreCase))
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
            return;
        }
        Directory.CreateDirectory(folder);
        Run(SystemFile("icacls.exe"), [folder, "/inheritance:r", "/grant:r", "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F"]);

        var temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            WriteSupportTool(FirewallBundlePath, temporary);
            File.Move(temporary, executable, overwrite: true);
            if (profile is not null)
                WriteJson(config, new AgentConfig(profile.Origin, profile.DeviceId, profile.DeviceKey,
                    CertificateSha256: profile.CertificateSha256));
            if (registered is null)
                Run(SystemFile("sc.exe"), ["create", FirewallService, "binPath=", $"\"{executable}\"",
                    "start=", "auto", "DisplayName=", "SLC LabLink Web Firewall"]);
            service.Refresh();
            service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
        }
        finally { File.Delete(temporary); }
    }
}
