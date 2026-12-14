using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Classroom.Client;
using Microsoft.Win32;

namespace ClassroomSetupPreview;

internal static partial class Installer
{
    private static string SystemFile(string file) => Path.Combine(Environment.SystemDirectory, file);
    private static string CreateStage(string parent)
        => Directory.CreateDirectory(Path.Combine(parent, "stage-" + Guid.NewGuid().ToString("N"))).FullName;
    private static void DeleteStage(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, true);
    }

    private static string Run(string executable, IEnumerable<string> args, Dictionary<string, string>? environment = null,
        string? input = null)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input is not null,
            StandardInputEncoding = input is null ? null : new UTF8Encoding(false)
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        if (environment is not null)
            foreach (var (name, value) in environment) info.Environment[name] = value;
        using var process = Process.Start(info) ?? throw new IOException($"เปิด {Path.GetFileName(executable)} ไม่สำเร็จ");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (input is not null)
        {
            process.StandardInput.Write(input);
            process.StandardInput.Close();
        }
        if (!process.WaitForExit(120000))
        {
            process.Kill(true);
            throw new TimeoutException($"{Path.GetFileName(executable)} ใช้เวลานานเกินไป");
        }
        if (process.ExitCode != 0)
        {
            var detail = errors.GetAwaiter().GetResult().Trim();
            if (detail.Length == 0) detail = output.GetAwaiter().GetResult().Trim();
            throw new IOException($"{Path.GetFileName(executable)} ({process.ExitCode}) {detail}");
        }
        return output.GetAwaiter().GetResult();
    }

    private static Stream Resource(string name) => Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
        ?? throw new FileNotFoundException($"ชุดติดตั้งไม่มี {name}");

    private const string GuardBundlePath = "guard/" + ProductIdentity.Supervisor + ".exe";
    private const string FirewallBundlePath = "firewall/SLC LabLink Web Filter.exe";
    private const string UpdateServiceBundlePath = "update-service/" + StationPackage.ServiceExe;
    private const string PublicKeyBundlePath = "trust/" + StationPackage.Key;
    private const string SignatureBundlePath = "trust/" + StationPackage.Inventory;

    private static void WriteSupportTool(string name, string destination)
    {
        using var bundle = new EmbeddedApplications();
        using var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write);
        bundle.SupportTool(name).CopyTo(output);
    }

    internal static string VerifyBundle()
    {
        var findings = new List<string> { $"{ProductIdentity.Name} Setup {BundleVersion}" };
        var roles = new Dictionary<string, string[]>
        {
            ["teacher"] = [$"Teacher/{ProductIdentity.Teacher}.exe", $"Server/{ProductIdentity.Server}.exe", "Media/mediamtx.exe",
                "Media/mediamtx.yaml", "Teacher/ffmpeg.exe", "Teacher/Classroom.Teacher.dll"],
            ["student"] = [$"{ProductIdentity.Student}.exe", "ffmpeg.exe", "Classroom.Student.dll"]
        };
        using var bundle = new EmbeddedApplications();
        foreach (var (role, needed) in roles)
        {
            var files = bundle.Files(role).ToDictionary(file => file.Path, file => file.Length);
            foreach (var entry in needed)
            {
                if (files.GetValueOrDefault(entry) <= 0) throw new InvalidDataException($"Missing {role}/{entry}");
            }
            if (role == "student" && files.Keys.Any(name => name.StartsWith("extension/", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(name).StartsWith(ProductIdentity.BrowserHost, StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(name).StartsWith("Classroom.BrowserHost", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Student package includes a retired browser extension component");
            findings.Add($"{role}: {files.Count} files");
        }
        using var guard = bundle.SupportTool(GuardBundlePath).Parts[0].Open();
        if (guard.ReadByte() != 'M' || guard.ReadByte() != 'Z') throw new InvalidDataException("Invalid student supervisor");
        findings.Add("student supervisor: valid Windows executable header");
        using var firewall = bundle.SupportTool(FirewallBundlePath).Parts[0].Open();
        if (firewall.ReadByte() != 'M' || firewall.ReadByte() != 'Z') throw new InvalidDataException("Invalid Windows Firewall service");
        findings.Add("student firewall service: valid Windows executable header");
        bundle.VerifyStation();
        findings.Add("station: ECDSA P-256 signature and all application, supervisor and service files verified");
        bundle.VerifyHashes();
        findings.Add("embedded file parts: SHA-256 verified");
        return string.Join(Environment.NewLine, findings);
    }

    private static void ExtractEmbedded(string role, string destination, Action<InstallProgress> report, int from, int through)
    {
        using var bundle = new EmbeddedApplications();
        var last = from;
        bundle.ExtractRole(role, destination, fraction =>
        {
            int percent = from + (int)(fraction * (through - from));
            if (percent <= last) return;
            last = percent;
            report(new(percent));
        });
    }

    private static void Extract(Stream source, string destination)
    {
        using var archive = new ZipArchive(source, ZipArchiveMode.Read, true);
        if (archive.Entries.Count is < 1 or > 3000 || archive.Entries.Sum(entry => entry.Length) > 1_250_000_000)
            throw new InvalidDataException("ชุดโปรแกรมมีขนาดผิดปกติ");
        archive.ExtractToDirectory(destination);
    }

    private static string? PublishApp(string role, string root, string staging, Action stop, Action finalize, bool reportRestoration = false,
        string? roomBackup = null, NetworkChoice? network = null, string? networkSnapshot = null)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        staging = Path.TrimEndingDirectorySeparator(Path.GetFullPath(staging));
        if (!string.Equals(Path.GetDirectoryName(staging), root, StringComparison.OrdinalIgnoreCase) ||
            !IsInstallerBackup(Path.GetFileName(staging), "stage-"))
            throw new IOException("ตำแหน่งไฟล์ชั่วคราวอยู่นอกโฟลเดอร์ติดตั้ง");
        var app = App(root);
        EnsureInstallPathIsLocal(app);
        EnsureInstallPathIsLocal(staging);
        stop();
        bool hadPrevious = Directory.Exists(app);
        var transaction = BeginSwap(role, root, hadPrevious, roomBackup, network, networkSnapshot);
        var previous = Path.Combine(root, "previous-" + transaction.Id);
        bool movedPrevious = false;
        bool published = false;
        try
        {
            if (hadPrevious)
            {
                MoveAppWithRetry(app, previous, stop);
                movedPrevious = true;
            }
            Directory.Move(staging, app);
            published = true;
            finalize();
        }
        catch (Exception error)
        {
            try
            {
                if (published && Directory.Exists(app)) Directory.Move(app, staging);
                if (movedPrevious) Directory.Move(previous, app);
                // A failed room rollback leaves its backup for the recovery screen.
                if (roomBackup is null || !Directory.Exists(roomBackup))
                    CompleteSwap(root, transaction);
            }
            catch (Exception rollback)
            {
                throw new IOException($"คืนไฟล์โปรแกรมเดิมไม่สำเร็จ ({rollback.Message}) · สำรองอยู่ที่ {previous}",
                    new AggregateException(error, rollback));
            }
            if (reportRestoration && hadPrevious)
                throw new IOException($"คืนไฟล์โปรแกรมรุ่นเดิมแล้ว · {error.Message}", error);
            throw;
        }
        return CombineCleanupWarnings(CompleteSwap(root, transaction), CleanupPreviousApplications(root));
    }

    private static void MoveAppWithRetry(string source, string destination, Action stop)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException &&
                (error.HResult & 0xffff) is 5 or 32 or 33)
            {
                if (attempt == 5)
                    throw new IOException($"Windows ย้ายโฟลเดอร์โปรแกรมไม่ได้ · {source} · ปิดหน้าต่างที่เปิดไฟล์ในโฟลเดอร์นี้และตรวจสิทธิ์ แล้วลองอีกครั้ง", error);
                Thread.Sleep(200 * (attempt + 1));
                stop();
            }
        }
    }

    private static bool IsInstallerBackup(string name, string prefix) =>
        name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _);

    private static string PrepareMaintenanceFolder(string root)
    {
        var destination = Path.Combine(root, "maintenance");
        EnsureInstallPathIsLocal(destination);
        Directory.CreateDirectory(destination);
        foreach (var path in Directory.EnumerateFiles(root, "network-*.json"))
        {
            if (!IsInstallerBackup(Path.GetFileNameWithoutExtension(path), "network-")) continue;
            try
            {
                EnsureInstallPathIsLocal(path);
                File.Move(path, Path.Combine(destination, Path.GetFileName(path)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return destination;
    }

    private static void EnsureInstallPathIsLocal(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if (Path.Exists(current) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"ตำแหน่งไฟล์ติดตั้งถูกชี้ไปที่อื่น · {current}");
        }
    }

    private static string? CleanupPreviousApplications(string root)
    {
        var leftovers = new List<string>();
        try
        {
            foreach (var path in Directory.EnumerateDirectories(root, "previous-*"))
            {
                var name = Path.GetFileName(path);
                if (!IsInstallerBackup(name, "previous-")) continue;
                try
                {
                    EnsureInstallPathIsLocal(path);
                    WithRetirementRetry(() =>
                    {
                        if (Directory.Exists(path)) DeleteRetiredTree(path, []);
                    });
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    leftovers.Add(name);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return $"โปรแกรมพร้อมใช้ · ตรวจโฟลเดอร์ไฟล์รุ่นเดิมไม่ได้ที่ {root}";
        }
        return leftovers.Count > 0
            ? $"โปรแกรมพร้อมใช้ · ลบไฟล์รุ่นเดิมไม่ครบที่ {root} ({leftovers.Count} โฟลเดอร์)"
            : null;
    }

    private static string? CombineCleanupWarnings(string? first, string? second) =>
        first is null ? second : second is null ? first : $"{first}\n{second}";

    private static string? RetireStandaloneStudent(string installedApp, Action<string> log)
    {
        var root = LegacyStudent;
        var parent = Path.GetDirectoryName(root)!;
        if (!Directory.Exists(parent)) return null;
        var failed = new List<string>();
        try
        {
            EnsureInstallPathIsLocal(parent);
            var name = Path.GetFileName(root);
            var backups = Directory.GetDirectories(parent, name + ".*").Where(path =>
                IsInstallerBackup(Path.GetFileName(path), name + ".previous-") ||
                IsInstallerBackup(Path.GetFileName(path), name + ".update-"));
            var currentVersion = AssemblyName.GetAssemblyName(Path.Combine(installedApp, "Classroom.Student.dll")).Version!;
            var activeData = Config.Read([StudentConfig], "student.json").Data;
            foreach (var path in backups.Prepend(root))
            {
                if (!Directory.Exists(path)) continue;
                try { RetireStandaloneStudentFolder(path, path == root, currentVersion, activeData, log); }
                catch (Exception error) when (IsRetirementError(error))
                {
                    failed.Add(Path.GetFileName(path));
                    log($"Windows ลบไฟล์รุ่นเดิมที่ {path} ไม่สำเร็จ · {error.Message}");
                }
            }
        }
        catch (Exception error) when (IsRetirementError(error))
        {
            log($"Windows ตรวจไฟล์รุ่นเดิมที่ {parent} ไม่สำเร็จ · {error.Message}");
            return $"โปรแกรมพร้อมใช้ · ตรวจโฟลเดอร์ไฟล์รุ่นเดิมไม่ได้ที่ {parent}";
        }
        return failed.Count == 0 ? null :
            $"โปรแกรมพร้อมใช้ · ลบไฟล์โปรแกรมบนเครื่องผู้ใช้เดิมไม่ครบที่ {parent} ({failed.Count} โฟลเดอร์)";
    }

    private static void RetireStandaloneStudentFolder(string root, bool standalone, Version currentVersion,
        string? activeData, Action<string> log)
    {
        const string marker = "Classroom.Student.dll";
        EnsureInstallPathIsLocal(root);
        var assembly = Path.Combine(root, marker);
        var profile = Path.Combine(root, "student.json");
        EnsureInstallPathIsLocal(assembly);
        EnsureInstallPathIsLocal(profile);
        if (File.Exists(assembly))
        {
            var legacy = AssemblyName.GetAssemblyName(assembly);
            if (legacy.Name != "Classroom.Student" || legacy.Version > currentVersion) return;
        }
        else if (standalone && (!File.Exists(profile) || ReadStudentConfiguration(profile).DeviceId is null)) return;

        string? legacyData = null;
        if (File.Exists(profile))
        {
            try { legacyData = Config.Read([profile], "student.json").Data; }
            catch (System.Text.Json.JsonException) { }
        }
        var data = new[] { activeData, legacyData }.OfType<string>().Select(Path.TrimEndingDirectorySeparator)
            .Where(path => IsAtOrBelow(path, root)).ToArray();
        var markers = new[] { profile, assembly };
        var protectedPaths = data.Concat(markers).ToArray();
        WithRetirementRetry(() =>
        {
            if (!Directory.Exists(root)) return;
            EnsureInstallPathIsLocal(root);
            StopStandaloneStudent(root, log);
            DeleteRetiredTree(root, protectedPaths);
            foreach (var path in markers)
                if (!data.Any(directory => IsAtOrBelow(path, directory))) DeleteRetiredFile(path);
            if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
        });
        if (!standalone) return;
        var startup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Classroom Student.lnk");
        EnsureInstallPathIsLocal(startup);
        if (File.Exists(startup) && string.Equals(WindowsShortcut.ReadTarget(startup),
            Path.Combine(root, "Classroom.Student.exe"), StringComparison.OrdinalIgnoreCase))
            WithRetirementRetry(() => DeleteRetiredFile(startup));
    }

    private static bool IsRetirementError(Exception error) => error is IOException or UnauthorizedAccessException or
        BadImageFormatException or System.Runtime.InteropServices.COMException or System.Text.Json.JsonException or ArgumentException;

    private static bool IsAtOrBelow(string path, string directory) =>
        string.Equals(path, directory, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static void WithRetirementRetry(Action action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { action(); return; }
            catch (Exception error) when (attempt < 5 && error is IOException or UnauthorizedAccessException &&
                (error.HResult & 0xffff) is 5 or 32 or 33 or 145)
            {
                Thread.Sleep(200 * (attempt + 1));
            }
        }
    }

    private static void DeleteRetiredTree(string path, IReadOnlyCollection<string> protectedPaths)
    {
        if (protectedPaths.Any(directory => IsAtOrBelow(path, directory))) return;
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            if (attributes.HasFlag(FileAttributes.Directory)) Directory.Delete(path);
            else File.Delete(path);
            return;
        }
        if (!attributes.HasFlag(FileAttributes.Directory))
        {
            DeleteRetiredFile(path);
            return;
        }
        foreach (var entry in Directory.GetFileSystemEntries(path))
            DeleteRetiredTree(entry, protectedPaths);
        if (!protectedPaths.Any(item => IsAtOrBelow(item, path))) Directory.Delete(path);
    }

    private static void DeleteRetiredFile(string path)
    {
        if (!File.Exists(path)) return;
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReadOnly) && !attributes.HasFlag(FileAttributes.ReparsePoint))
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        File.Delete(path);
    }

    private static void StopApp(string name, string exactPath, bool graceful, Action<string>? log = null,
        Action<int>? onTerminated = null)
    {
        if (!File.Exists(exactPath)) return;
        using var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                try
                {
                    if (process.Id == current.Id || process.HasExited || process.SessionId != current.SessionId ||
                        !string.Equals(process.MainModule?.FileName, exactPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    continue;
                }
                log?.Invoke($"กำลังปิด {Path.GetFileName(exactPath)}");
                try
                {
                    if (graceful && process.CloseMainWindow() && process.WaitForExit(2500)) continue;
                    if (process.HasExited) continue;
                    process.Kill();
                    if (!process.WaitForExit(5000)) throw new IOException($"ปิด {Path.GetFileName(exactPath)} ไม่สำเร็จ");
                    onTerminated?.Invoke(process.Id);
                }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
                catch (System.ComponentModel.Win32Exception error)
                {
                    throw new IOException($"Windows ปิด {Path.GetFileName(exactPath)} ไม่สำเร็จ · {error.Message}", error);
                }
            }
        }
    }

    private static void RegisterStudentGuard(bool replaceProgram = false, bool keepProgram = false)
    {
        var guard = Path.Combine(StudentRoot, ProductIdentity.Supervisor + ".exe");
        bool existing = File.Exists(guard);
        if (keepProgram && !existing)
            throw new InvalidOperationException("ไม่พบโปรแกรมเริ่มอัตโนมัติของเครื่องผู้ใช้ กรุณาซ่อมแซมการติดตั้ง");
        if (!keepProgram && (replaceProgram || !existing ||
            !Version.TryParse(FileVersionInfo.GetVersionInfo(guard).FileVersion, out var current) ||
            current < new Version(BundleBuildVersion.ToString(3) + ".0")))
        {
            var temporary = guard + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                WriteSupportTool(GuardBundlePath, temporary);
                if (existing) StopApp(ProductIdentity.Supervisor, guard, false);
                File.Move(temporary, guard, true);
            }
            finally { File.Delete(temporary); }
        }
        var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup,
            Environment.SpecialFolderOption.DoNotVerify);
        if (startup.Length == 0) throw new InvalidOperationException("ไม่พบโฟลเดอร์ Startup ของบัญชี Windows นี้");
        RegisterStudentStartup(startup, guard, keepExisting: keepProgram);
    }

    internal static void RegisterStudentStartup(string startup, string guard, bool keepExisting = false)
    {
        var shortcut = Path.Combine(startup, ProductIdentity.Supervisor + ".lnk");
        if (File.Exists(shortcut))
        {
            if (!string.Equals(WindowsShortcut.ReadTarget(shortcut), guard, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("พบทางลัดเปิดอัตโนมัติชื่อเดียวกันที่ชี้ไปยังโปรแกรมอื่น");
            if (keepExisting) return;
        }
        WindowsShortcut.Save(shortcut, guard, null, ProductIdentity.StudentDisplayName);
    }

    private static void RemoveLegacyStudentRegistration()
    {
        var previous = Path.Combine(StudentRoot, "Classroom.StudentGuard.exe");
        var scheduler = SystemFile("schtasks.exe");
        RemoveTask(TaskName, Path.Combine(StudentRoot, ProductIdentity.Supervisor + ".exe"));
        if (!File.Exists(previous)) return;
        bool removed = RemoveTask(LegacyTaskName, previous);
        StopApp("Classroom.StudentGuard", previous, false);
        if (removed)
        {
            try { File.Delete(previous); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        bool RemoveTask(string name, string executable)
        {
            try
            {
                var xml = XDocument.Parse(Run(scheduler, ["/Query", "/TN", name, "/XML"]));
                var command = xml.Descendants().FirstOrDefault(node => node.Name.LocalName == "Command")?.Value.Trim('"');
                if (!string.Equals(command, executable, StringComparison.OrdinalIgnoreCase)) return false;
                Run(scheduler, ["/Delete", "/TN", name, "/F"]);
                return true;
            }
            catch (Exception error) when (error is IOException or System.Xml.XmlException or TimeoutException) { return false; }
        }
    }

    private static string? UpdateShortcuts(string role)
    {
        try
        {
            var shortcuts = Environment.GetFolderPath(Environment.SpecialFolder.Programs,
                Environment.SpecialFolderOption.DoNotVerify);
            if (string.IsNullOrEmpty(shortcuts)) throw new IOException("ไม่พบโฟลเดอร์ Start Menu");
            var root = App(RootFor(role));
            UpdateStartMenuShortcut(role == "teacher", shortcuts, root, ExecutableFor(role, root), ConfigurationFor(role));
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            return "สร้างทางลัดใน Start Menu ไม่สำเร็จ · " + error.Message;
        }
    }

    internal static void UpdateStartMenuShortcut(bool teacher, string shortcuts, string root, string executable, string configuration)
    {
        var name = teacher ? ProductIdentity.TeacherDisplayName : ProductIdentity.StudentDisplayName;
        var formerName = teacher ? ProductIdentity.Teacher : ProductIdentity.Student;
        var previousPaths = new[]
        {
            Path.Combine(shortcuts, formerName + ".lnk"),
            Path.Combine(shortcuts, teacher ? "Classroom Teacher.lnk" : "Classroom Student.lnk")
        };
        var programFolder = teacher ? Path.Combine(root, "Teacher") : root;
        var formerProgram = Path.Combine(programFolder, teacher ? "Classroom.Teacher.exe" : "Classroom.Student.exe");
        var brandedProgram = Path.Combine(programFolder, formerName + ".exe");
        var previous = previousPaths.Where(IsLabLinkShortcut).ToArray();
        bool IsLabLinkShortcut(string shortcut)
        {
            if (!File.Exists(shortcut)) return false;
            var target = WindowsShortcut.ReadTarget(shortcut);
            return string.Equals(target, brandedProgram, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(target, formerProgram, StringComparison.OrdinalIgnoreCase) ||
                (!teacher && string.Equals(target, Path.Combine(LegacyStudent, "Classroom.Student.exe"),
                    StringComparison.OrdinalIgnoreCase));
        }
        string path = Path.Combine(shortcuts, name + ".lnk");
        if (!teacher && previous.Length == 0 && !File.Exists(path)) return;
        if (File.Exists(path) && !IsLabLinkShortcut(path))
            throw new IOException($"มีทางลัดชื่อ {name} ที่ชี้ไปยังโปรแกรมอื่น");
        WindowsShortcut.Save(path, executable, configuration, name);
        foreach (var shortcut in previous)
        {
            try { File.Delete(shortcut); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static void CreateTeacherDesktopShortcut(string desktop, string root)
    {
        var path = Path.Combine(desktop, ProductIdentity.Name + ".lnk");
        EnsureInstallPathIsLocal(path);
        var executable = ExecutableFor("teacher", App(root));
        if (File.Exists(path))
        {
            var target = WindowsShortcut.ReadTarget(path);
            if (!string.Equals(target, executable, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(target, Path.Combine(App(root), "Teacher", "Classroom.Teacher.exe"), StringComparison.OrdinalIgnoreCase))
                throw new IOException("มีทางลัดชื่อ SLC LabLink อยู่แล้วและชี้ไปที่โปรแกรมอื่น");
        }
        WindowsShortcut.Save(path, executable, Path.Combine(root, "teacher.json"), ProductIdentity.Name);
    }

    private static bool HasStudentSupervisor => File.Exists(Path.Combine(StudentRoot, ProductIdentity.Supervisor + ".exe"));

    private static void StopStudentSupervisor()
    {
        if (HasStudentSupervisor)
        {
            try { Run(SystemFile("schtasks.exe"), ["/End", "/TN", TaskName]); }
            catch (IOException) { }
            StopApp(ProductIdentity.Supervisor, Path.Combine(StudentRoot, ProductIdentity.Supervisor + ".exe"), false);
        }
        var legacy = Path.Combine(StudentRoot, "Classroom.StudentGuard.exe");
        if (File.Exists(legacy))
        {
            try { Run(SystemFile("schtasks.exe"), ["/End", "/TN", LegacyTaskName]); }
            catch (IOException) { }
            StopApp("Classroom.StudentGuard", legacy, false);
        }
    }

    internal static string? StartStudentSupervisor()
    {
        var root = StudentRoot;
        var executable = Path.Combine(root, ProductIdentity.Supervisor + ".exe");
        using var process = Process.Start(new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root
        }) ?? throw new IOException($"เปิด {ProductIdentity.StudentDisplayName} ไม่สำเร็จ");
        return null;
    }

    internal static void StartInstalledTeacher()
    {
        var executable = ExecutableFor("teacher", App(TeacherRoot));
        if (!File.Exists(executable) || !File.Exists(TeacherConfig))
            throw new FileNotFoundException("ไม่พบไฟล์โปรแกรมหรือค่าติดตั้งบนเครื่องผู้ดูแล");
        var launch = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        launch.ArgumentList.Add(TeacherConfig);
        using var process = Process.Start(launch) ?? throw new IOException($"เปิด {ProductIdentity.TeacherDisplayName} ไม่สำเร็จ");
    }

    private static string? RegisterInstalledProduct(string role)
    {
        bool teacher = role == "teacher";
        var registry = teacher ? Registry.LocalMachine : Registry.CurrentUser;
        var product = teacher ? ProductIdentity.Teacher : ProductIdentity.Student;
        try
        {
            var root = RootFor(role);
            using var entry = registry.CreateSubKey($@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{product}");
            entry.SetValue("DisplayName", ProductIdentity.Name);
            entry.SetValue("Publisher", ProductIdentity.Developer);
            entry.SetValue("Comments", ProductIdentity.FullName);
            entry.SetValue("DisplayVersion", InstalledDisplayVersion(role)?.ToString(3) ?? BundleVersion);
            entry.SetValue("InstallLocation", root);
            entry.SetValue("DisplayIcon", ExecutableFor(role, App(root)) + ",0");
            entry.SetValue("NoModify", 1, RegistryValueKind.DWord);
            entry.SetValue("NoRemove", 1, RegistryValueKind.DWord);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return "โปรแกรมพร้อมใช้ · บันทึกข้อมูลผู้เผยแพร่ในรายการโปรแกรมของ Windows ไม่สำเร็จ";
        }
        return null;
    }

    private static void RunPowerShell(string operation, NetworkChoice choice, string snapshot = "")
    {
        using var resource = Resource("Network.ps1");
        using var reader = new StreamReader(resource);
        var script = reader.ReadToEnd();
        Run(SystemFile(@"WindowsPowerShell\v1.0\powershell.exe"),
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))],
            new Dictionary<string, string>
            {
                ["CLASSROOM_SETUP_NETWORK"] = System.Text.Json.JsonSerializer.Serialize(choice),
                ["CLASSROOM_SETUP_OPERATION"] = operation,
                ["CLASSROOM_SETUP_SNAPSHOT"] = snapshot
            });
    }

    private static void EnableTeacherDiscovery()
    {
        var config = Config.Read([TeacherConfig], "teacher.json");
        var configured = new Uri(config.Origin);
        if (configured.Scheme != Uri.UriSchemeHttps || config.CertificateSha256 is null) return;
        var origin = LanDiscovery.PreferredOrigin(configured) ?? configured;
        RunPowerShell("discovery", new NetworkChoice(0, origin.IdnHost, "", origin.Port));
    }

    internal static void PublishInstalledReleases()
    {
        RequireAdmin();
        if (!File.Exists(TeacherConfig)) throw new IOException("ติดตั้งเครื่องผู้ดูแลก่อนเผยแพร่อัปเดต");
        using var operation = AcquireTeacherMaintenance();
        PublishReleases();
    }

    private static string? RefreshBundlePublication(Action<InstallProgress> report)
    {
        report(new(94, "กำลังเผยแพร่ชุดอัปเดตสำหรับเครื่องผู้ใช้ผ่าน LAN"));
        try
        {
            PublishReleases();
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            System.Text.Json.JsonException)
        {
            return "ติดตั้งโปรแกรมแล้ว แต่เผยแพร่ชุดอัปเดต LAN ไม่สำเร็จ · " + error.Message;
        }
    }

    private static void PublishReleases()
    {
        RequireAdmin();
        if (!File.Exists(TeacherConfig)) throw new IOException("ติดตั้งเครื่องผู้ดูแลก่อนเผยแพร่อัปเดต");
        using var publication = new FileStream(Path.Combine(Lab, "release-publication.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
        using var bundle = new EmbeddedApplications();
        foreach (var role in new[] { "student", "teacher" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(Lab, "updates", role)).FullName;
            var manifestPath = Path.Combine(directory, "release.json");
            if (File.Exists(manifestPath))
            {
                LanRelease? current = null;
                try { current = System.Text.Json.JsonSerializer.Deserialize<LanRelease>(File.ReadAllText(manifestPath), Config.Json); }
                catch (System.Text.Json.JsonException) { } // Rebuild a damaged manifest from this bundle.
                if (current is not null && current.IsValid(role) && Version.Parse(current.Version) > BundleBuildVersion)
                    continue;
            }
            var build = BundleBuildVersion.ToString(3);
            var path = Path.Combine(directory, build + ".zip");
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                bundle.WriteLanRelease(role, temporary);
                using var package = File.OpenRead(temporary);
                var release = new LanRelease(role, build, package.Length, Convert.ToHexString(SHA256.HashData(package)),
                    BundleVersion, FullStation: role == "student");
                package.Dispose();
                File.Move(temporary, path, true);
                WriteJson(manifestPath, release);
                PruneReleasePackages(directory, BundleBuildVersion);
            }
            finally { File.Delete(temporary); }
        }
    }

    private static void PruneReleasePackages(string directory, Version current)
    {
        try
        {
            EnsureInstallPathIsLocal(directory);
            var older = Directory.EnumerateFiles(directory, "*.zip")
                .Select(path => (Path: path, Name: Path.GetFileNameWithoutExtension(path)))
                .Select(package => (package.Path, package.Name, Version: Version.TryParse(package.Name, out var parsed) ? parsed : null))
                .Where(package => package.Version is { Build: >= 0, Revision: -1 } version &&
                    version.ToString(3) == package.Name && version < current)
                .OrderByDescending(package => package.Version)
                .Skip(1)
                .ToArray();
            foreach (var package in older)
            {
                try
                {
                    EnsureInstallPathIsLocal(package.Path);
                    File.Delete(package.Path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
