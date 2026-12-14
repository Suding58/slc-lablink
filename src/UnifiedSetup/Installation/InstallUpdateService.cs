using System.Security.AccessControl;
using System.ServiceProcess;
using Classroom.Client;
using Microsoft.Win32;
using static Classroom.Client.StationPackage;

namespace ClassroomSetupPreview;

internal static partial class Installer
{
    internal static void InstallUpdateService(string sid)
    {
        RequireAdmin();
        var root = StationPackage.Root;
        var exe = Path.Combine(root, ServiceExe);
        EnsureInstallPathIsLocal(exe);
        using var registration = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Service);
        if (registration is not null && !string.Equals(registration.GetValue("ImagePath")?.ToString()?.Trim('"'),
                exe, StringComparison.OrdinalIgnoreCase))
            throw new IOException("ชื่อ Update Service ถูกใช้โดยโปรแกรมอื่น");
        using var bundle = new EmbeddedApplications();
        bundle.VerifyStation();
        var permissions = new DirectorySecurity();
        permissions.SetSecurityDescriptorSddlForm("O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;GRGX;;;BU)");
        var folder = Directory.CreateDirectory(root);
        folder.SetAccessControl(permissions);
        using var service = new ServiceController(Service);
        if (registration is not null && service.Status != ServiceControllerStatus.Stopped)
        {
            if (service.Status != ServiceControllerStatus.StopPending) service.Stop(stopDependentServices: false);
            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
        }

        void Install(string name, Action<Stream> write)
        {
            var file = Path.Combine(root, name);
            EnsureInstallPathIsLocal(file);
            var stage = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var output = File.Open(stage, FileMode.CreateNew, FileAccess.Write)) write(output);
                File.Move(stage, file, true);
            }
            finally { File.Delete(stage); }
        }
        Install(ServiceExe, bundle.SupportTool(UpdateServiceBundlePath).CopyTo);
        Install(Key, bundle.SupportTool(PublicKeyBundlePath).CopyTo);
        Install("account.sid", stream => stream.Write(System.Text.Encoding.ASCII.GetBytes(sid)));
        File.Delete(Path.Combine(root, "transaction"));
        Run(SystemFile("sc.exe"), [registration is null ? "create" : "config", Service,
            "binPath=", $"\"{exe}\"", "type=", "own", "start=", "auto", "obj=", "LocalSystem",
            "DisplayName=", "SLC LabLink Update Service"]);
        service.Refresh();
        service.Start();
        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
    }
}
