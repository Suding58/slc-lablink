using System.Diagnostics;
using System.Text.Json.Nodes;
using Classroom.Client;
using Classroom.Desktop;

namespace ClassroomSetupPreview;

internal static partial class Installer
{
    internal static string? RepairProblem(string role)
    {
        if (!File.Exists(ConfigurationFor(role)) && !InspectRecovery(role).CanRepair) return $"ต้องมีการติดตั้งจาก {ProductIdentity.Setup} บนเครื่องนี้ก่อน";
        Version? version = null;
        try { version = InstalledVersion(role); }
        catch (Exception error) when (error is BadImageFormatException or IOException) { }
        if (version is not null && new Version(version.ToString(3)) > BundleBuildVersion)
            return $"ใช้ตัวติดตั้งรุ่น {(InstalledDisplayVersion(role) ?? version).ToString(3)} ขึ้นไปเพื่อซ่อมโปรแกรม";
        return null;
    }

    internal static string? Repair(string role, Action<InstallProgress> report, bool deferStart = false)
    {
        if (role == "teacher") RequireAdmin();
        var root = RootFor(role);
        RecoverBeforeStaging(role, root, report);
        if (RepairProblem(role) is { } problem) throw new InvalidOperationException(problem);
        report(new(5, "กำลังตรวจความพร้อมก่อนซ่อมแซม"));
        RequireReadiness(role, null, false);
        if (role == "student") _ = ReadStudentConfiguration(ConfigurationFor(role));
        else _ = Config.Read([ConfigurationFor(role)], role + ".json");

        var staging = CreateOperationStage(root);
        bool changed = false;
        bool completed = false;
        string? cleanupWarning;
        string? shortcutWarning = null;
        try
        {
            report(new(8, "กำลังเตรียมไฟล์โปรแกรมสำหรับซ่อมแซม"));
            ExtractEmbedded(role, staging, report, 8, 46);
            using var teacherOperation = role == "teacher" ? AcquireTeacherMaintenance() : null;
            using var maintenance = role == "student" ? AcquireStudentMaintenance() : null;
            try
            {
                if (RepairProblem(role) is { } raced) throw new InvalidOperationException(raced);
                cleanupWarning = PublishApp(role, root, staging, () =>
                {
                    report(new(50, "กำลังปิดโปรแกรมเดิมและเปลี่ยนไฟล์"));
                    if (role == "student" && deferStart) StopStudentSupervisor();
                    StopInstalledApp(role, root, detail => report(new(50, detail)));
                }, () =>
                {
                    if (role == "teacher") ExpandInstalledRoom(report, 61);
                    report(new(65, "กำลังทดสอบเปิดโปรแกรมเบื้องหลัง"));
                    VerifyAppStartup(role, ExecutableFor(role, App(root)));
                    if (role == "teacher") EnableTeacherDiscovery();
                    if (role == "student")
                    {
                        changed = true;
                        report(new(81, "กำลังซ่อมการเปิดอัตโนมัติของเครื่องผู้ใช้"));
                        RegisterStudentGuard(replaceProgram: true);
                    }
                    report(new(88, "กำลังตรวจทางลัดโปรแกรม"));
                    shortcutWarning = UpdateShortcuts(role);
                }, reportRestoration: true);
                if (role == "student")
                    cleanupWarning = CombineCleanupWarnings(cleanupWarning,
                        RetireStandaloneStudent(App(root), detail => report(new(91, detail))));
                else
                    cleanupWarning = CombineCleanupWarnings(cleanupWarning, RefreshBundlePublication(report));
                completed = true;
            }
            finally
            {
                maintenance?.ReleaseMutex();
                if (!deferStart && changed && !completed) StartStudentSupervisorAfterRepair(report);
            }
            if (changed)
            {
                RemoveLegacyStudentRegistration();
                LegacyBrowserRegistration.Remove(Local);
                if (!deferStart) StartStudentSupervisor();
            }
            report(new(97, "กำลังบันทึกข้อมูลโปรแกรมใน Windows"));
            return CombineCleanupWarnings(CombineCleanupWarnings(cleanupWarning, shortcutWarning), RegisterInstalledProduct(role));
        }
        finally { RemoveOperationStage(root, staging); }
    }

    private static void StartStudentSupervisorAfterRepair(Action<InstallProgress> report)
    {
        try { StartStudentSupervisor(); }
        catch (Exception error)
        {
            report(new(0, $"สั่งเริ่ม {ProductIdentity.StudentDisplayName} ไม่สำเร็จ · {error.Message}"));
        }
    }

    private static void VerifyAppStartup(string role, string executable)
    {
        var directory = CreateStage(role == "teacher" ? Lab : StudentRoot);
        var marker = Path.Combine(directory, "ready.txt");
        try
        {
            var config = PrepareStartupConfiguration(role, ConfigurationFor(role), directory);
            VerifyStartup(executable, config, marker);
        }
        finally
        {
            try { DeleteStage(directory); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            if (role == "teacher")
            {
                try { DeleteStage(SetupLaunchProbe.BrowserFolderFor(marker)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static string PrepareStartupConfiguration(string role, string path, string directory)
    {
        var settings = Config.Read([path], role + ".json");
        if (role == "teacher" && settings.LocalHost is { } local)
        {
            var original = Path.GetDirectoryName(local.ServerConfig)!;
            var serverSettings = JsonNode.Parse(File.ReadAllText(local.ServerConfig))?.AsObject()
                ?? throw new InvalidDataException("ไม่พบค่าเซิร์ฟเวอร์สำหรับทดสอบโปรแกรม");
            foreach (var field in new[] { "certificate", "studentLookupEnvironmentFile", "studentLookupMockFile" })
                if (serverSettings[field]?.GetValue<string>() is { } value)
                    serverSettings[field] = Path.GetFullPath(value, original);
            serverSettings["data"] = Path.Combine(directory, "probe.sqlite");
            serverSettings["devices"] = new JsonArray();
            var serverConfig = Path.Combine(directory, "server.json");
            WriteJson(serverConfig, serverSettings);
            settings = settings with { LocalHost = local with { ServerConfig = serverConfig } };
        }
        else if (role == "student")
            settings = settings with { Data = directory };
        var config = Path.Combine(directory, role + ".json");
        WriteJson(config, settings);
        return config;
    }

    private static void VerifyStartup(string executable, string configuration, string marker)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        start.ArgumentList.Add(configuration);
        start.ArgumentList.Add("--setup-probe");
        start.ArgumentList.Add(marker);
        using var candidate = Process.Start(start) ?? throw new IOException("เปิดโปรแกรมเพื่อทดสอบไม่สำเร็จ");
        if (!candidate.WaitForExit(35000))
        {
            try { candidate.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (candidate.HasExited) { }
            candidate.WaitForExit(4000);
            throw new IOException("โปรแกรมรุ่นใหม่ไม่พร้อมภายในเวลาที่กำหนด");
        }
        var result = File.Exists(marker) ? File.ReadAllText(marker).Trim() : "";
        if (candidate.ExitCode == 0 && result == "ready") return;
        if (result.StartsWith("failed: ", StringComparison.Ordinal))
            throw new IOException("โปรแกรมเปิดไม่สำเร็จ · " + result["failed: ".Length..]);
        throw new IOException($"โปรแกรมยังไม่ยืนยันว่าเปิดสำเร็จ (รหัส {candidate.ExitCode})");
    }
}
