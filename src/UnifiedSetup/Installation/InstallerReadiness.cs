using System.IO.Compression;
using System.Net;
using Microsoft.Win32;

namespace ClassroomSetupPreview;

internal sealed record SetupCheck(string Name, bool Passed, string Detail);

internal static partial class Installer
{
    private const long InstallationBuffer = 128L * 1024 * 1024;

    internal static SetupCheck[] CheckReadiness(string role, NetworkChoice? network, bool includeReleases,
        bool checkInstallerElevation = false)
    {
        var checkingTeacher = role == "teacher";
        var requiresElevation = checkingTeacher || checkInstallerElevation;
        var webView = WebViewVersion();
        var checks = new List<SetupCheck>
        {
            new("สิทธิ์ Windows", !requiresElevation || IsAdmin,
                !requiresElevation ? "ติดตั้งไฟล์สำหรับบัญชี Windows นี้" :
                IsAdmin ? checkingTeacher ? "ตัวติดตั้งมีสิทธิ์ผู้ดูแล" : "ตัวติดตั้งมีสิทธิ์ตั้งบริการ LocalSystem"
                    : "เปิดตัวติดตั้งด้วย Run as administrator"),
            new("Microsoft Edge WebView2", webView is not null,
                webView is null ? "ติดตั้ง Microsoft Edge WebView2 Runtime แล้วตรวจอีกครั้ง" : $"พบ Runtime รุ่น {webView}")
        };

        using (var bundle = new EmbeddedApplications())
        {
            long needed = bundle.Files(role).Sum(file => file.Length) + InstallationBuffer;
            if (checkingTeacher && includeReleases)
            {
                needed += bundle.Files("teacher").Concat(bundle.Files("student"))
                    .Sum(file => file.CompressedLength);
            }
            var free = AvailableBytes(RootFor(role));
            checks.Add(new SetupCheck("พื้นที่ว่าง", free >= needed,
                $"ว่าง {InMiB(free):N0} MB · ต้องมีอย่างน้อย {InMiB(needed):N0} MB"));
        }

        if (network is not null)
        {
            var adapter = Adapters().FirstOrDefault(item => item.Index == network.Index);
            if (adapter is null)
                checks.Add(new SetupCheck("อะแดปเตอร์ LAN", false, "เชื่อมต่ออะแดปเตอร์ที่เลือกแล้วตรวจอีกครั้ง"));
            else
            {
                var assigned = IPAddress.TryParse(network.Address, out var address) && IPv4Interfaces()
                    .Any(item => item.Index == network.Index &&
                        item.Properties.UnicastAddresses.Any(ip => ip.Address.Equals(address)));
                checks.Add(new SetupCheck("IP ปัจจุบัน", assigned, assigned ? $"{adapter.Name} · {network.Address}" :
                    "IP ของอะแดปเตอร์เปลี่ยนแล้ว ย้อนกลับไปตรวจเครือข่ายอีกครั้ง"));
            }
        }
        return checks.ToArray();
    }

    private static Version? WebViewVersion()
    {
        const string edge = @"SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry32),
            (RegistryHive.CurrentUser, RegistryView.Default) })
        {
            using var registry = RegistryKey.OpenBaseKey(hive, view);
            using var product = registry.OpenSubKey(edge);
            if (product?.GetValue("pv") is string value && Version.TryParse(value, out var version) && version > new Version(0, 0, 0, 0))
                return version;
        }
        return null;
    }

    private static long AvailableBytes(string path) => new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;
    private static double InMiB(long bytes) => bytes / (1024d * 1024);

    private static void RequireReadiness(string role, NetworkChoice? network, bool includeReleases)
    {
        var failures = CheckReadiness(role, network, includeReleases).Where(check => !check.Passed).ToArray();
        if (failures.Length > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures.Select(check => check.Detail)));
    }

    private static void RequireSpace(string root, long needed)
    {
        if (AvailableBytes(root) < needed)
            throw new InvalidOperationException($"พื้นที่ว่างไม่พอสำหรับอัปเดต ต้องมีอย่างน้อย {InMiB(needed):N0} MB");
    }
}
