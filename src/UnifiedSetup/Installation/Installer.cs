using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using Classroom.Client;
using Classroom.Desktop;

namespace ClassroomSetupPreview;

internal sealed record NetworkChoice(int Index, string Address, string Room, int Port);
internal sealed record DetectedAdapter(int Index, string Name, string Address, bool HasGateway);

internal sealed class TeacherAddressChanged(int oldPort) : InvalidOperationException(
    $"ใช้พอร์ต {oldPort} เพื่อเก็บข้อมูลห้องเดิมและการจับคู่ หรือเลือกสร้างห้องใหม่ในหน้าตั้งค่าเครื่อง");

internal static partial class Installer
{
    internal static readonly string TeacherRoot = InstalledRoot(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), ProductIdentity.Name,
        "Classroom Control", "teacher.json");
    internal static string StudentRoot => InstalledRoot(Local,
        Path.Combine(ProductIdentity.Name, "Student"), Path.Combine("ClassroomControl", "Student"), "student.json");
    private static string LegacyStudent => Path.Combine(Local, "Programs", "ClassroomMvpStudent");
    private static string Local => StudentOperations.StudentLocal;
    private static string TeacherConfig => Path.Combine(TeacherRoot, "teacher.json");
    private static string StudentConfig => Path.Combine(StudentRoot, "student.json");
    private static string Lab => Path.Combine(TeacherRoot, "lab");
    internal static bool HasTeacherAccount => File.Exists(Path.Combine(Lab, "server.json"));
    internal static bool HasTeacherRoom => File.Exists(TeacherConfig) || Directory.Exists(Lab);
    private static string App(string root) => Path.Combine(root, "app");
    internal static string BundleVersion => ProductIdentity.DisplayVersion(typeof(Installer).Assembly);
    internal static Version BundleBuildVersion => new(typeof(Installer).Assembly.GetName().Version!.ToString(3));

    internal static string? InstalledTeacherAddress(string role)
    {
        var path = ConfigurationFor(role);
        if (!File.Exists(path)) return null;
        return Config.Read([path], role + ".json").Origin.TrimEnd('/');
    }

    internal static string? ReadTeacherAddress()
    {
        try { return InstalledTeacherAddress("teacher"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }

    internal static string? ReadTeacherRoomName()
    {
        try
        {
            using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(TeacherRoot, "room.json")));
            return data.RootElement.ValueKind == JsonValueKind.Object &&
                data.RootElement.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                ? name.GetString() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    private static string UserSid => WindowsIdentity.GetCurrent().User!.Value;
    private static string TaskName => ProductIdentity.Supervisor + " " + UserSid;
    private static string LegacyTaskName => "Classroom Student Supervisor " + UserSid;
    internal static bool IsAdmin => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    private static string InstalledRoot(string parent, string current, string legacy, string profile)
    {
        var branded = Path.Combine(parent, current);
        var previous = Path.Combine(parent, legacy);
        return !File.Exists(Path.Combine(branded, profile)) && File.Exists(Path.Combine(previous, profile)) ? previous : branded;
    }

    internal static DetectedAdapter[] Adapters() => IPv4Interfaces()
        .Select(item =>
        {
            var (adapter, properties, index) = item;
            var ip = properties.UnicastAddresses.FirstOrDefault(x => IPv4(x.Address) && !x.Address.ToString().StartsWith("169.254."));
            return new DetectedAdapter(index, adapter.Name, ip?.Address.ToString() ?? "",
                properties.GatewayAddresses.Any(gateway => IPv4(gateway.Address)));
        }).ToArray();

    private static IEnumerable<(NetworkInterface Adapter, IPInterfaceProperties Properties, int Index)> IPv4Interfaces()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel ||
                !adapter.Supports(NetworkInterfaceComponent.IPv4))
                continue;

            IPInterfaceProperties properties;
            int index;
            try
            {
                properties = adapter.GetIPProperties();
                index = properties.GetIPv4Properties()?.Index ?? -1;
            }
            catch (NetworkInformationException)
            {
                // A filter or an adapter changing state can be listed without usable IPv4 properties.
                continue;
            }
            if (index > 0) yield return (adapter, properties, index);
        }
    }

    private static bool IPv4(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork &&
        !address.Equals(IPAddress.Any) && !IPAddress.IsLoopback(address);

    internal static AgentConfig ReadStation(string profile) => Config.ReadStationProfile(profile);

    internal static AgentConfig? ReadInstalledStudentProfile() =>
        ReadInstalledStudentConfiguration() is { PendingPairing: null } paired ? paired : null;

    internal static AgentConfig? ReadInstalledStudentConfiguration()
    {
        try
        {
            var profile = File.Exists(StudentConfig) ? StudentConfig : Path.Combine(LegacyStudent, "student.json");
            return File.Exists(profile) ? ReadStudentConfiguration(profile) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException) { return null; }
    }

    private static AgentConfig ReadStudentConfiguration(string path)
    {
        var config = Config.Read([path], "student.json");
        return config.PendingPairing is null ? Config.ValidateStationProfile(config) : config;
    }

    internal static string? InstallStudent(AgentConfig config, Action<InstallProgress> report, bool keepLocalData = false, bool deferStart = false)
    {
        report(new(5, "กำลังตรวจความพร้อมของเครื่องผู้ใช้"));
        RequireReadiness("student", null, false);
        Directory.CreateDirectory(StudentRoot);
        using var operation = AcquireStudentMaintenance();
        string? cleanupWarning;
        string? shortcutWarning = null;
        bool replacing = Directory.Exists(App(StudentRoot));
        bool guardTouched = false;
        bool installed = false;
        try
        {
            if (RecoverInterrupted("student", StudentRoot, report) && keepLocalData &&
                ReadInstalledStudentConfiguration() is { } restoredProfile)
                config = restoredProfile with { StationName = config.StationName };
            string staging = CreateOperationStage(StudentRoot);
            try
            {
                report(new(8, $"กำลังจัดวางไฟล์ {ProductIdentity.StudentDisplayName}"));
                ExtractEmbedded("student", staging, report, 8, 46);
                var previousProfile = ReadInstalledStudentConfiguration();
                var data = previousProfile is not null && previousProfile.DeviceId == config.DeviceId &&
                    previousProfile.DeviceKey == config.DeviceKey && previousProfile.PendingPairing == config.PendingPairing ? previousProfile.Data : null;
                var clean = config with { LocalHost = null, Ffmpeg = Path.Combine(App(StudentRoot), "ffmpeg.exe"),
                    Data = data ?? (keepLocalData ? config.Data : null) };
                cleanupWarning = PublishApp("student", StudentRoot, staging, () =>
                {
                    report(new(50, "กำลังปิดโปรแกรมรุ่นเดิมและเปลี่ยนไฟล์โปรแกรม"));
                    if (deferStart) StopStudentSupervisor();
                    StopInstalledApp("student", StudentRoot, detail => report(new(50, detail)));
                }, () =>
                {
                    var configBackup = File.Exists(StudentConfig) ? File.ReadAllBytes(StudentConfig) : null;
                    try
                    {
                        report(new(60, "กำลังบันทึกค่าการเชื่อมต่อ"));
                        WriteJson(StudentConfig, clean);
                        report(new(70, "กำลังทดสอบเปิดโปรแกรมเบื้องหลัง"));
                        VerifyAppStartup("student", ExecutableFor("student", App(StudentRoot)));
                        shortcutWarning = UpdateShortcuts("student");
                        report(new(83, "กำลังลงทะเบียนให้เริ่มเมื่อเข้า Windows"));
                        guardTouched = true;
                        RegisterStudentGuard(replaceProgram: true);
                    }
                    catch
                    {
                        if (configBackup is null) File.Delete(StudentConfig);
                        else File.WriteAllBytes(StudentConfig, configBackup);
                        throw;
                    }
                });
                report(new(91, "กำลังตรวจและเก็บกวาดไฟล์โปรแกรมรุ่นเดิม"));
                cleanupWarning = CombineCleanupWarnings(cleanupWarning,
                    RetireStandaloneStudent(App(StudentRoot), detail => report(new(91, detail))));
                installed = true;
            }
            finally { RemoveOperationStage(StudentRoot, staging); }
        }
        finally
        {
            operation.ReleaseMutex();
            if (!deferStart && replacing && guardTouched && !installed) StartStudentSupervisorAfterRepair(report);
        }
        RemoveLegacyStudentRegistration();
        LegacyBrowserRegistration.Remove(Local);
        if (!deferStart) StartStudentSupervisor();
        report(new(97, "กำลังบันทึกข้อมูลโปรแกรมใน Windows"));
        return CombineCleanupWarnings(CombineCleanupWarnings(cleanupWarning, shortcutWarning), RegisterInstalledProduct("student"));
    }

    internal static string? InstallTeacher(NetworkChoice choice, Action<InstallProgress> report, TeacherAccountSetup? account = null,
        bool resetRoom = false, bool desktopShortcut = false)
    {
        RequireAdmin();
        if ((resetRoom && account is null) ||
            (account is not null && (!TeacherCredentials.ValidNew(account.Account) || !TeacherCredentials.ValidRecoveryCode(account.RecoveryCode))))
            throw new InvalidDataException("ตรวจชื่อบัญชี รหัสผ่าน และรหัสกู้คืนของผู้ดูแล");
        report(new(5, "กำลังตรวจความพร้อมของเครื่องผู้ดูแลและเครือข่าย"));
        RequireReadiness("teacher", choice, true);
        Directory.CreateDirectory(TeacherRoot);
        using var operation = AcquireTeacherMaintenance();
        RecoverInterrupted("teacher", TeacherRoot, report);
        var previous = resetRoom ? null : InstalledTeacherAddress("teacher");
        var previousPort = previous is null ? choice.Port : new Uri(previous).Port;
        var origin = $"https://{choice.Address}:{choice.Port}/";
        if (previousPort != choice.Port)
            throw new TeacherAddressChanged(previousPort);
        if (choice.Port is < 1 or > 65535 or 5079 or 8889 ||
            !IPAddress.TryParse(choice.Address, out var address) || !IPv4(address) ||
            !Adapters().Any(adapter => adapter.Index == choice.Index))
            throw new InvalidDataException("ตรวจ IPv4 อะแดปเตอร์ และพอร์ตของเครื่องผู้ดูแล");
        var maintenance = PrepareMaintenanceFolder(TeacherRoot);
        var staging = CreateOperationStage(TeacherRoot);
        var snapshot = Path.Combine(maintenance, "network-" + Guid.NewGuid().ToString("N") + ".json");
        var roomBackup = resetRoom ? Path.Combine(TeacherRoot, "previous-room-" + Guid.NewGuid().ToString("N")) : null;
        var newLab = resetRoom || !HasTeacherAccount;
        var schoolLookup = newLab ? ExistingSchoolLookup() : null;
        bool changed = false;
        bool keepSnapshot = false;
        string? cleanupWarning = null;
        string? shortcutWarning = null;
        void Configure()
        {
            report(new(57, newLab ? "กำลังเตรียมข้อมูลห้องเรียน" : "กำลังใช้ข้อมูลห้องเรียนเดิม"));
            if (newLab) CreateLab(choice, origin, account, schoolLookup);
            else ExpandInstalledRoom(report, 59);
            report(new(64, $"กำลังเปิดพอร์ต {ProductIdentity.Name} สำหรับ LAN"));
            RunPowerShell("firewall", choice, snapshot);
            report(new(72, "กำลังทดสอบเปิดโปรแกรมและเซิร์ฟเวอร์เบื้องหลัง"));
            VerifyAppStartup("teacher", ExecutableFor("teacher", App(TeacherRoot)));
            report(new(80, "กำลังจัดชุดอัปเดตสำหรับ LAN"));
            PublishReleases();
            WriteJson(Path.Combine(TeacherRoot, "room.json"), new { name = choice.Room });
            report(new(90, "กำลังสร้างทางลัดใน Start Menu"));
            shortcutWarning = UpdateShortcuts("teacher");
            if (!newLab && account is not null)
            {
                report(new(92, "กำลังบันทึกบัญชีผู้ดูแล"));
                Run(TeacherServerExecutable(), ["--set-installed-teacher-account", Path.Combine(Lab, "server.json")],
                    input: JsonSerializer.Serialize(account, Config.Json));
            }
        }
        try
        {
            report(new(8, "กำลังจัดวางไฟล์โปรแกรมและเซิร์ฟเวอร์"));
            ExtractEmbedded("teacher", staging, report, 8, 39);
            report(new(41, "กำลังสำรองกฎ Windows Firewall"));
            RunPowerShell("snapshot", choice, snapshot);
            var programCleanupWarning = PublishApp("teacher", TeacherRoot, staging, () =>
                StopInstalledApp("teacher", TeacherRoot, detail => report(new(45, detail))),
                () =>
                {
                    changed = true;
                    if (resetRoom)
                    {
                        report(new(54, "กำลังเตรียมสร้างห้องใหม่"));
                        cleanupWarning = ReplaceTeacherRoom(TeacherRoot, Configure, roomBackup);
                    }
                    else Configure();
                }, roomBackup: roomBackup, network: choice, networkSnapshot: snapshot);
            cleanupWarning = CombineCleanupWarnings(cleanupWarning, programCleanupWarning);
        }
        catch (Exception failure)
        {
            if (changed)
            {
                try { RunPowerShell("restore", choice, snapshot); }
                catch (Exception error)
                {
                    keepSnapshot = true;
                    throw new IOException($"{failure.Message} · คืนกฎ Windows Firewall ไม่ได้ ({error.Message}) · สำรองที่ {snapshot}",
                        new AggregateException(failure, error));
                }
            }
            throw;
        }
        finally
        {
            if (!keepSnapshot)
            {
                try { File.Delete(snapshot); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            RemoveOperationStage(TeacherRoot, staging);
        }
        if (desktopShortcut)
        {
            report(new(95, "กำลังสร้างทางลัดบนเดสก์ท็อป"));
            try { CreateTeacherDesktopShortcut(StudentOperations.InteractiveDesktop, TeacherRoot); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
                or System.ComponentModel.Win32Exception)
            {
                cleanupWarning = CombineCleanupWarnings(cleanupWarning, "สร้างทางลัดบนเดสก์ท็อปไม่สำเร็จ · " + error.Message);
            }
        }
        report(new(97, "กำลังบันทึกข้อมูลโปรแกรมใน Windows"));
        return CombineCleanupWarnings(CombineCleanupWarnings(cleanupWarning, shortcutWarning), RegisterInstalledProduct("teacher"));
    }

    internal static string? ReplaceTeacherRoom(string root, Action install, string? retainedBackup = null)
    {
        root = Path.GetFullPath(root);
        var lab = Path.Combine(root, "lab");
        var backup = retainedBackup ?? Path.Combine(root, "previous-room-" + Guid.NewGuid().ToString("N"));
        var savedLab = Path.Combine(backup, "lab");
        string[] settings = ["teacher.json", "room.json"];
        bool prepared = false;
        Directory.CreateDirectory(backup);
        try
        {
            foreach (var name in settings)
            {
                var path = Path.Combine(root, name);
                if (File.Exists(path)) File.Copy(path, Path.Combine(backup, name));
            }
            if (Directory.Exists(lab)) Directory.Move(lab, savedLab);
            prepared = true;
            install();
        }
        catch (Exception failure)
        {
            try
            {
                if (prepared)
                {
                    DeleteStage(lab);
                    if (Directory.Exists(savedLab)) Directory.Move(savedLab, lab);
                    foreach (var name in settings)
                    {
                        var saved = Path.Combine(backup, name);
                        var active = Path.Combine(root, name);
                        if (File.Exists(saved)) File.Copy(saved, active, overwrite: true);
                        else File.Delete(active);
                    }
                }
                DeleteStage(backup);
            }
            catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"{failure.Message} · คืนข้อมูลเดิมไม่ครบ ({restore.Message}) · ตรวจข้อมูลที่ {backup}",
                    new AggregateException(failure, restore));
            }
            throw;
        }
        if (retainedBackup is not null) return null;
        try { DeleteStage(backup); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return $"ติดตั้งห้องใหม่แล้ว แต่ลบข้อมูลเดิมได้ไม่ครบ · ตรวจโฟลเดอร์ {backup}";
        }
        return null;
    }

    private static string? ExistingSchoolLookup()
    {
        var path = Path.Combine(Lab, "server.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var settings = JsonDocument.Parse(File.ReadAllText(path));
            if (settings.RootElement.ValueKind == JsonValueKind.Object &&
                settings.RootElement.TryGetProperty("studentLookupEnvironmentFile", out var file) &&
                file.ValueKind == JsonValueKind.String && file.GetString() is { Length: > 0 } value)
            {
                var full = Path.GetFullPath(value, Lab);
                var relative = Path.GetRelativePath(Lab, full);
                var external = Path.IsPathRooted(relative) ||
                    relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
                return external && File.Exists(full) ? full : null;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        return null;
    }

    private static void CreateLab(NetworkChoice choice, string origin, TeacherAccountSetup? account, string? schoolLookup)
    {
        var temporaryLab = CreateStage(TeacherRoot);
        try
        {
            Run(SystemFile("icacls.exe"), [temporaryLab, "/inheritance:r", "/grant:r", $"*{UserSid}:(OI)(CI)F",
            "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F"]);
            var server = TeacherServerExecutable();
            Run(server, [account is null ? "--initialize" : "--initialize-account", temporaryLab, origin,
                StationEnrollment.RoomCapacity.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                input: account is null ? null : JsonSerializer.Serialize(account, Config.Json));
            if (schoolLookup is not null)
            {
                var configPath = Path.Combine(temporaryLab, "server.json");
                var settings = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
                settings["studentLookupEnvironmentFile"] = schoolLookup;
                WriteJson(configPath, settings);
            }
            using var key = RSA.Create(2048);
            var request = new CertificateRequest($"CN={choice.Address}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Parse(choice.Address));
            if (choice.Address != IPAddress.Loopback.ToString()) names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
            using var tls = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(3));
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            File.WriteAllBytes(Path.Combine(temporaryLab, "server.pfx"), tls.Export(X509ContentType.Pfx, password));
            File.WriteAllText(Path.Combine(temporaryLab, "certificate-password.txt"), password);
            var pin = tls.GetCertHashString(HashAlgorithmName.SHA256);
            var host = new LocalHostConfig(server, Path.Combine(Lab, "server.json"), Path.Combine(Lab, "certificate-password.txt"),
                Path.Combine(App(TeacherRoot), "Media", "mediamtx.exe"), Path.Combine(App(TeacherRoot), "Media", "mediamtx.yaml"));
            var profiles = Path.Combine(temporaryLab, "stations");
            Directory.CreateDirectory(profiles);
            foreach (var file in Directory.EnumerateFiles(temporaryLab, "pc*.json")
                .Where(file => StationEnrollment.DeviceId(Path.GetFileNameWithoutExtension(file)) != null))
            {
                var agent = Config.Read([file], "student.json");
                WriteJson(Path.Combine(profiles, Path.GetFileName(file)), agent with { CertificateSha256 = pin });
                File.Delete(file);
            }
            File.Delete(Path.Combine(temporaryLab, "teacher.json"));
            Directory.Move(temporaryLab, Lab);
            try
            {
                WriteJson(TeacherConfig, new AgentConfig(origin, Ffmpeg: Path.Combine(App(TeacherRoot), "Teacher", "ffmpeg.exe"),
                    CertificateSha256: pin, LocalHost: host));
            }
            catch
            {
                Directory.Move(Lab, temporaryLab);
                throw;
            }
        }
        finally { DeleteStage(temporaryLab); }
    }

    private static void ExpandInstalledRoom(Action<InstallProgress> report, int percent)
    {
        if (!HasTeacherAccount) return;
        report(new(percent, $"กำลังตรวจสอบและขยายห้องให้รองรับ {StationEnrollment.RoomCapacity} เครื่อง"));
        Run(TeacherServerExecutable(), ["--expand-room", Path.Combine(Lab, "server.json")]);
    }

    private static string TeacherServerExecutable() =>
        ProductIdentity.Executable(Path.Combine(App(TeacherRoot), "Server"), ProductIdentity.Server, "Classroom.Server");

    private static Mutex AcquireStudentMaintenance()
    {
        var mutex = new Mutex(false, $@"Local\ClassroomStudentMaintenance-{UserSid}");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(10))) throw new IOException($"{ProductIdentity.StudentDisplayName} กำลังบำรุงรักษาอยู่");
            return mutex;
        }
        catch (AbandonedMutexException) { return mutex; }
        catch { mutex.Dispose(); throw; }
    }

    private static FileStream AcquireTeacherMaintenance()
    {
        try
        {
            return new FileStream(Path.Combine(TeacherRoot, "maintenance.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
        }
        catch (IOException error) { throw new IOException("เครื่องผู้ดูแลกำลังติดตั้ง อัปเดต หรือซ่อมแซมอยู่", error); }
    }

    private static void RequireAdmin()
    {
        if (!IsAdmin) throw new UnauthorizedAccessException("เปิดตัวติดตั้งด้วย Run as administrator");
    }

    internal static void WriteJson<T>(string path, T value)
    {
        var previous = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(previous, JsonSerializer.Serialize(value, Config.Json));
            File.Move(previous, path, true);
        }
        finally { File.Delete(previous); }
    }
}
