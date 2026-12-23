using System.Diagnostics;
using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using Classroom.Client;
using Classroom.Desktop;

namespace ClassroomSetupPreview;

internal static partial class Installer
{
    private static readonly Version StartupProbeVersion = new(1, 4, 5);

    private static string RootFor(string role) => role == "teacher" ? TeacherRoot : StudentRoot;
    private static string ConfigurationFor(string role) => role == "teacher" ? TeacherConfig : StudentConfig;
    private static string ExecutableFor(string role, string root) => role == "teacher"
        ? ProductIdentity.Executable(Path.Combine(root, "Teacher"), ProductIdentity.Teacher, "Classroom.Teacher")
        : ProductIdentity.Executable(root, ProductIdentity.Student, "Classroom.Student");

    private static string ProgramAssembly(string role, string executable) => Path.Combine(Path.GetDirectoryName(executable)!,
        role == "teacher" ? "Classroom.Teacher.dll" : "Classroom.Student.dll");

    private static void StopInstalledApp(string role, string root, Action<string> log)
    {
        var app = App(root);
        var journal = new RuntimeJournal(role == "teacher" ? "Teacher" : "Student");
        void Stop(string directory, string name, bool graceful = false) =>
            StopApp(name, Path.Combine(directory, name + ".exe"), graceful, log, graceful ? id =>
            {
                journal.ForgetRun(id);
                journal.Write("maintenance_stop", id);
            } : null);

        if (role == "teacher")
        {
            var teacher = Path.Combine(app, "Teacher");
            var server = Path.Combine(app, "Server");
            Stop(teacher, ProductIdentity.Teacher, graceful: true);
            Stop(teacher, "Classroom.Teacher", graceful: true);
            Stop(teacher, "ffmpeg");
            Stop(server, ProductIdentity.Server);
            Stop(server, "Classroom.Server");
            Stop(Path.Combine(app, "Media"), "mediamtx");
        }
        else
        {
            Stop(app, ProductIdentity.Student, graceful: true);
            Stop(app, "Classroom.Student", graceful: true);
            Stop(app, ProductIdentity.BrowserHost);
            Stop(app, "Classroom.BrowserHost");
            Stop(app, "ffmpeg");
            StopStandaloneStudent(LegacyStudent, log);
        }
    }

    private static void StopStandaloneStudent(string root, Action<string> log)
    {
        if (!Directory.Exists(root)) return;
        EnsureInstallPathIsLocal(root);
        StopApp("Classroom.StudentGuard", Path.Combine(root, "Classroom.StudentGuard.exe"), false, log);
        StopApp(ProductIdentity.Supervisor, Path.Combine(root, ProductIdentity.Supervisor + ".exe"), false, log);
        var journal = new RuntimeJournal("Student");
        foreach (var name in new[] { "Classroom.Student", ProductIdentity.Student })
            StopApp(name, Path.Combine(root, name + ".exe"), true, log, id =>
            {
                journal.ForgetRun(id);
                journal.Write("maintenance_stop", id);
            });
        foreach (var name in new[] { "Classroom.BrowserHost", ProductIdentity.BrowserHost, "ffmpeg",
            "Classroom.StudentUpdate", "Classroom.StudentSetup" })
            StopApp(name, Path.Combine(root, name + ".exe"), false, log);
    }

    internal static Version? InstalledVersion(string role)
    {
        var executable = ExecutableFor(role, App(RootFor(role)));
        var file = ProgramAssembly(role, executable);
        try
        {
            if (File.Exists(file)) return AssemblyName.GetAssemblyName(file).Version;
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or UnauthorizedAccessException) { }
        return ExecutableFileVersion(executable);
    }

    internal static Version? InstalledDisplayVersion(string role) =>
        ExecutableFileVersion(ExecutableFor(role, App(RootFor(role)))) ?? InstalledVersion(role);

    private static Version? ExecutableFileVersion(string executable)
    {
        if (!File.Exists(executable)) return null;
        try
        {
            var version = FileVersionInfo.GetVersionInfo(executable);
            return version.FileVersion is not { Length: > 0 } ? null : new Version(version.FileMajorPart, version.FileMinorPart,
                version.FileBuildPart, version.FilePrivatePart);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    internal static bool MatchesBundleVersion(Version? installed) =>
        installed is { Build: >= 0 } && new Version(installed.ToString(3)) == BundleBuildVersion;

    private static HttpClient UpdateClient(string role)
    {
        var config = Config.Read([ConfigurationFor(role)], role + ".json");
        if (config.PendingPairing is not null)
            throw new InvalidOperationException("จับคู่ห้องให้เสร็จก่อนตรวจอัปเดตผ่าน LAN");
        var origin = new Uri(config.Origin);
        if (origin.Scheme != "https") throw new InvalidDataException("การอัปเดตต้องใช้ HTTPS");
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        if (config.CertificateSha256 is { } pin)
            handler.ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
                request.RequestUri?.Authority == origin.Authority && TlsPin.MatchesOrigin(pin, certificate, errors, origin);
        var client = new HttpClient(handler) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(20) };
        if (role == "student")
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", $"{config.DeviceId}.{config.DeviceKey}");
        return client;
    }

    internal static async Task<LanRelease?> CheckRelease(string role)
    {
        var installed = InstalledVersion(role) ?? throw new InvalidOperationException($"ยังไม่มีการติดตั้งจาก {ProductIdentity.Setup}");
        using var client = UpdateClient(role);
        using var response = await client.GetAsync($"api/updates/{role}/manifest").ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var release = await response.Content.ReadFromJsonAsync<LanRelease>().ConfigureAwait(false);
        if (release is null || !release.IsValid(role)) throw new InvalidDataException("ข้อมูลรุ่นอัปเดตไม่ถูกต้อง");
        var offered = Version.Parse(release.Version);
        if (offered <= new Version(installed.ToString(3))) return null;
        if (offered < StartupProbeVersion)
            throw new InvalidDataException("ขอให้เครื่องผู้ดูแลเผยแพร่รุ่น 1.4.5 ขึ้นไปเพื่อใช้อัปเดตแบบตรวจการเปิดโปรแกรม");
        return release;
    }

    internal static async Task<string?> Update(string role, LanRelease release, Action<InstallProgress> report,
        bool deferStart = false, bool remoteStudent = false)
    {
        if (role == "teacher") RequireAdmin();
        if (role == "student" && (!release.FullStation ||
            !File.Exists(Path.Combine(StationPackage.Root, StationPackage.Key))))
            throw new InvalidOperationException("ต้องติดตั้ง Update Service และเผยแพร่ชุดอัปเดตแบบลงลายเซ็นก่อน");
        var root = RootFor(role);
        RecoverBeforeStaging(role, root, report);
        var installed = InstalledVersion(role) ?? throw new InvalidOperationException($"ยังไม่มีการติดตั้งจาก {ProductIdentity.Setup}");
        if (!release.IsValid(role) || Version.Parse(release.Version) < StartupProbeVersion ||
            Version.Parse(release.Version) <= new Version(installed.ToString(3)))
            throw new InvalidDataException("เลือกได้เฉพาะชุดอัปเดตที่ใหม่กว่ารุ่นปัจจุบัน");
        report(new(5, "กำลังตรวจความพร้อมก่อนอัปเดต"));
        if (role == "student") await StationServiceHealth.EnsureReady().ConfigureAwait(false);
        if (remoteStudent)
        {
            if (WebViewVersion() is null) throw new InvalidOperationException("ไม่พบ Microsoft Edge WebView2 Runtime");
        }
        else RequireReadiness(role, null, false);
        RequireSpace(root, release.Bytes + InstallationBuffer);
        var staging = CreateOperationStage(root);
        var zip = staging + ".zip";
        string? cleanupWarning;
        string? shortcutWarning = null;
        string? completionWarning;
        string? stagingWarning = null;
        try
        {
            report(new(8, "กำลังดาวน์โหลดชุดอัปเดตผ่าน LAN"));
            int lastProgress = 8;
            using (var client = UpdateClient(role))
            using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5)))
            using (var response = await client.GetAsync($"api/updates/{role}/package/{release.Version}",
                HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is { } size && size != release.Bytes)
                    throw new InvalidDataException("ขนาดชุดอัปเดตไม่ตรงกับข้อมูลรุ่น");
                using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var output = File.Create(zip);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[128 * 1024];
                long count = 0;
                while (true)
                {
                    int read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    if ((count += read) > release.Bytes) throw new InvalidDataException("ชุดอัปเดตใหญ่กว่าที่แจ้ง");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                    int percent = 8 + (int)(35L * count / release.Bytes);
                    if (percent > lastProgress)
                    {
                        lastProgress = percent;
                        report(new(percent));
                    }
                }
                if (count != release.Bytes || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(release.Sha256)))
                    throw new InvalidDataException("ตรวจสอบ SHA-256 ของชุดอัปเดตไม่ผ่าน");
            }
            report(new(46, "ตรวจไฟล์แล้ว กำลังแตกไฟล์รุ่นใหม่"));
            using (var contents = File.OpenRead(zip))
            {
                using (var archive = new System.IO.Compression.ZipArchive(contents, System.IO.Compression.ZipArchiveMode.Read, true))
                    RequireSpace(root, archive.Entries.Sum(entry => entry.Length) + InstallationBuffer);
                contents.Position = 0;
                if (role == "student")
                    StationServiceUpdate.ExtractVerified(contents, staging, release,
                        File.ReadAllBytes(Path.Combine(StationPackage.Root, StationPackage.Key)));
                else Extract(contents, staging);
            }
            var target = ExecutableFor(role, staging);
            var candidateAssembly = ProgramAssembly(role, target);
            if (!File.Exists(target) || !File.Exists(candidateAssembly) ||
                AssemblyName.GetAssemblyName(candidateAssembly).Version?.ToString(3) != release.Version ||
                release.DisplayVersion is { } display && ExecutableFileVersion(target)?.ToString(3) != display)
                throw new InvalidDataException("แพ็กเกจเป็นคนละรุ่นหรือคนละบทบาท");

            if (role == "student") await StationServiceHealth.EnsureReady().ConfigureAwait(false);
            using var teacherOperation = role == "teacher" ? AcquireTeacherMaintenance() : null;
            using var maintenance = role == "student" ? AcquireStudentMaintenance() : null;
            bool restartPrevious = false;
            try
            {

                var current = InstalledVersion(role);
                if (current is null || Version.Parse(release.Version) <= new Version(current.ToString(3)))
                    throw new InvalidOperationException("รุ่นที่ติดตั้งเปลี่ยนระหว่างดาวน์โหลด กรุณาตรวจอัปเดตอีกครั้ง");
                report(new(61, "กำลังเปลี่ยนรุ่นและเก็บค่าของเครื่องเดิม"));
                cleanupWarning = PublishApp(role, root, staging, () =>
                    {
                        if (role == "student")
                        {
                            restartPrevious = true;
                            StopStudentSupervisor();
                        }
                        StopInstalledApp(role, root, detail => report(new(61, detail)));
                    },
                    () =>
                    {
                        if (role == "teacher") ExpandInstalledRoom(report, 70);
                        report(new(73, "กำลังทดสอบเปิดโปรแกรมเบื้องหลัง"));
                        VerifyAppStartup(role, ExecutableFor(role, App(root)));
                        if (role == "student") RegisterStudentGuard(keepProgram: true);
                        else EnableTeacherDiscovery();
                        report(new(87, "กำลังตรวจทางลัดโปรแกรม"));
                        shortcutWarning = UpdateShortcuts(role);
                        if (role == "student")
                        {
                            report(new(89, "กำลังอัปเดตตัวช่วยเริ่มระบบและบริการ Windows"));
                            var support = Path.Combine(App(root), StationServiceUpdate.Support);
                            var guard = Path.Combine(root, StationPackage.Supervisor);
                            var backup = Path.Combine(support, "supervisor.previous");
                            File.Replace(Path.Combine(support, StationPackage.Supervisor), guard, backup);
                            try { StationServiceUpdate.Commit(support).GetAwaiter().GetResult(); }
                            catch
                            {
                                File.Replace(backup, guard, null);
                                throw;
                            }
                            restartPrevious = false;
                        }
                    }, reportRestoration: true);
                if (role == "student")
                {
                    var support = Path.Combine(App(root), StationServiceUpdate.Support);
                    try
                    {
                        EnsureInstallPathIsLocal(support);
                        foreach (var name in StationPackage.MachineFiles.Append(StationPackage.Inventory).Append("supervisor.previous"))
                            File.Delete(Path.Combine(support, name));
                        Directory.Delete(support);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { cleanupWarning = CombineCleanupWarnings(cleanupWarning, "ลบไฟล์สำรองของบริการไม่ครบ"); }
                }
                if (role == "student")
                    cleanupWarning = CombineCleanupWarnings(cleanupWarning,
                        RetireStandaloneStudent(App(root), detail => report(new(91, detail))));
                else if (Version.Parse(release.Version) == BundleBuildVersion)
                    cleanupWarning = CombineCleanupWarnings(cleanupWarning, RefreshBundlePublication(report));
            }
            finally
            {
                maintenance?.ReleaseMutex();
                if (restartPrevious && !deferStart)
                {
                    try { StartStudentSupervisor(); }
                    catch (Exception error) { new RuntimeJournal("Student", "updater").Write("rollback_restart_failed", error: error); }
                }
            }
            if (role == "student")
            {
                RemoveLegacyStudentRegistration();
                if (!File.Exists(Path.Combine(App(root), "extension", "manifest.json")))
                    LegacyBrowserRegistration.Remove(Local);
                if (!deferStart)
                {
                    try { StartStudentSupervisor(); }
                    catch (Exception error) when (remoteStudent && error is IOException or Win32Exception or UnauthorizedAccessException)
                    {
                        new RuntimeJournal("Student", "updater").Write("lan_update_restart_failed", error: error, reason: error.Message);
                        cleanupWarning = CombineCleanupWarnings(cleanupWarning,
                            "ติดตั้งไฟล์แล้ว แต่เปิดโปรแกรมใหม่ไม่สำเร็จ ให้เปิดโปรแกรมหรือเข้าสู่ Windows ใหม่");
                    }
                }
            }
            report(new(97, "กำลังบันทึกข้อมูลโปรแกรมใน Windows"));
            completionWarning = CombineCleanupWarnings(CombineCleanupWarnings(cleanupWarning, shortcutWarning), RegisterInstalledProduct(role));
        }
        finally
        {
            try
            {
                try { File.Delete(zip); }
                finally { RemoveOperationStage(root, staging); }
            }
            catch (Exception error) when (remoteStudent &&
                error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                new RuntimeJournal("Student", "updater").Write("lan_update_cleanup_failed", error: error, reason: error.Message);
                stagingWarning = "ลบไฟล์ชั่วคราวไม่ครบ ดูรายละเอียดในบันทึกอัปเดต";
            }
        }
        return CombineCleanupWarnings(completionWarning, stagingWarning);
    }

}
