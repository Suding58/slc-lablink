using System.Reflection;
using System.Text.Json;
using Classroom.Client;

namespace ClassroomSetupPreview;

internal sealed record RecoveryInfo(Version? Active, Version? Previous, bool Interrupted, bool CanRepair);

internal static partial class Installer
{
    private const string RecoveryMarker = "setup-recovery.json";
    private const string PreparationMarker = "setup-preparation.json";
    private sealed record InterruptedSwap(string Id, string? PreviousRoom, bool HadApp, string[] Settings,
        NetworkChoice? Network = null);

    internal static RecoveryInfo InspectRecovery(string role) => InspectRecovery(role, RootFor(role));

    private static RecoveryInfo InspectRecovery(string role, string root)
    {
        if (!Directory.Exists(root)) return new(null, null, false, false);
        EnsureInstallPathIsLocal(root);
        var transaction = ReadInterruptedSwap(root);
        var preparing = ReadPreparation(root) is not null;
        var active = RecoverableAppVersion(role, App(root));
        var previous = transaction is { } swap ? RecoverableAppVersion(role, Path.Combine(root, "previous-" + swap.Id)) :
            active is null && FindLegacyRecovery(role, root) is { } legacy ? RecoverableAppVersion(role, legacy) : null;
        if (transaction is { HadApp: true } && previous is null &&
            !Directory.Exists(Path.Combine(root, "previous-" + transaction.Id))) previous = active;
        var canRepair = File.Exists(Path.Combine(root, role + ".json")) ||
            transaction?.Settings.Contains(role + ".json", StringComparer.Ordinal) == true;
        if (preparing && transaction is null && canRepair) previous ??= active;
        return new(active, previous, transaction is not null || preparing || previous is not null, canRepair);
    }

    private static Version? RecoverableAppVersion(string role, string path)
    {
        EnsureInstallPathIsLocal(path);
        var exe = ExecutableFor(role, path);
        var assembly = ProgramAssembly(role, exe);
        EnsureInstallPathIsLocal(exe);
        EnsureInstallPathIsLocal(assembly);
        if (!File.Exists(exe) || !File.Exists(assembly)) return null;
        try
        {
            var version = AssemblyName.GetAssemblyName(assembly).Version;
            if (role == "teacher" && !File.Exists(ProductIdentity.Executable(Path.Combine(path, "Server"), ProductIdentity.Server, "Classroom.Server")))
                return null;
            return ExecutableFileVersion(exe) ?? version;
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? FindLegacyRecovery(string role, string root) =>
        Directory.EnumerateDirectories(root, "previous-*")
            .Where(path => IsInstallerBackup(Path.GetFileName(path), "previous-") && RecoverableAppVersion(role, path) is not null)
            .OrderByDescending(Directory.GetLastWriteTimeUtc).ThenBy(path => path, StringComparer.Ordinal).FirstOrDefault();

    private static void WriteRecoveryMarker<T>(string root, string name, T data)
    {
        var target = Path.Combine(root, name);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(file, data, Config.Json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, target);
        }
        finally { File.Delete(temporary); }
    }

    private static void SaveRecoveryFile(string source, string destination)
    {
        using var input = File.OpenRead(source);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(flushToDisk: true);
    }

    private static string? ReadPreparation(string root)
    {
        var marker = Path.Combine(root, PreparationMarker);
        EnsureInstallPathIsLocal(marker);
        if (!File.Exists(marker)) return null;
        var stage = JsonSerializer.Deserialize<string>(File.ReadAllText(marker), Config.Json);
        if (stage is null || !IsInstallerBackup(stage, "stage-"))
            throw new InvalidDataException("อ่านบันทึกเตรียมการติดตั้งไม่ได้");
        return Path.Combine(root, stage);
    }

    private static string CreateOperationStage(string root)
    {
        if (ReadPreparation(root) is not null) throw new IOException("พบไฟล์เตรียมติดตั้งจากครั้งก่อน กรุณากู้คืนก่อน");
        var stage = CreateStage(root);
        WriteRecoveryMarker(root, PreparationMarker, Path.GetFileName(stage));
        return stage;
    }

    private static void RemoveOperationStage(string root, string stage)
    {
        EnsureInstallPathIsLocal(stage);
        if (Directory.Exists(stage)) DeleteRetiredTree(stage, []);
        if (string.Equals(ReadPreparation(root), stage, StringComparison.OrdinalIgnoreCase))
            File.Delete(Path.Combine(root, PreparationMarker));
    }

    private static InterruptedSwap? ReadInterruptedSwap(string root)
    {
        var marker = Path.Combine(root, RecoveryMarker);
        EnsureInstallPathIsLocal(marker);
        if (!File.Exists(marker)) return null;
        var swap = JsonSerializer.Deserialize<InterruptedSwap>(File.ReadAllText(marker), Config.Json);
        if (swap is null || !Guid.TryParseExact(swap.Id, "N", out _) || swap.Settings is null ||
            swap.Settings.Any(name => name is not ("teacher.json" or "room.json" or "student.json")) ||
            (swap.PreviousRoom is not null && !IsInstallerBackup(swap.PreviousRoom, "previous-room-")))
            throw new InvalidDataException("อ่านบันทึกกู้คืนไม่ได้ กรุณาตรวจ Log ก่อนดำเนินการต่อ");
        return swap;
    }

    private static InterruptedSwap BeginSwap(string role, string root, bool hadApp, string? roomBackup,
        NetworkChoice? network, string? networkSnapshot)
    {
        if (ReadInterruptedSwap(root) is not null) throw new IOException("พบงานติดตั้งที่ยังไม่เสร็จ กรุณากู้คืนหรือซ่อมแซมก่อน");
        var id = Guid.NewGuid().ToString("N");
        var snapshot = Directory.CreateDirectory(Path.Combine(root, "recover-" + id)).FullName;
        var settings = (role == "teacher" ? new[] { "teacher.json", "room.json" } : ["student.json"])
            .Where(name => File.Exists(Path.Combine(root, name))).ToArray();
        foreach (var name in settings)
        {
            var path = Path.Combine(root, name);
            EnsureInstallPathIsLocal(path);
            SaveRecoveryFile(path, Path.Combine(snapshot, name));
        }
        if (networkSnapshot is not null)
        {
            EnsureInstallPathIsLocal(networkSnapshot);
            SaveRecoveryFile(networkSnapshot, Path.Combine(snapshot, "network.json"));
        }
        var swap = new InterruptedSwap(id, Path.GetFileName(roomBackup), hadApp, settings, network);
        WriteRecoveryMarker(root, RecoveryMarker, swap);
        return swap;
    }

    private static string? CompleteSwap(string root, InterruptedSwap swap)
    {
        File.Delete(Path.Combine(root, RecoveryMarker));
        try
        {
            var snapshot = Path.Combine(root, "recover-" + swap.Id);
            EnsureInstallPathIsLocal(snapshot);
            if (Directory.Exists(snapshot)) DeleteRetiredTree(snapshot, []);
            if (swap.PreviousRoom is { } room)
            {
                var backup = Path.Combine(root, room);
                EnsureInstallPathIsLocal(backup);
                if (Directory.Exists(backup)) DeleteRetiredTree(backup, []);
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return "งานเสร็จแล้ว แต่เก็บกวาดไฟล์ชั่วคราวของการกู้คืนได้ไม่ครบ"; }
    }

    private static bool RecoverInterrupted(string role, string root, Action<InstallProgress> report, bool continueInstall = true, bool stopApplications = true)
    {
        if (!Directory.Exists(root)) return false;
        var info = InspectRecovery(role, root);
        if (!info.Interrupted) return false;
        if (!continueInstall && info.Previous is null)
            throw new IOException("ไม่พบโปรแกรมรุ่นเดิมที่กู้ได้ ให้เลือกซ่อมแซมหรือติดตั้งต่อ");
        report(new(5, "พบงานที่ถูกขัดจังหวะ กำลังตรวจไฟล์และการตั้งค่าเดิม"));
        if (stopApplications) StopForRecovery(role, root);
        var app = App(root);
        if (ReadInterruptedSwap(root) is { } swap)
        {
            var snapshot = Path.Combine(root, "recover-" + swap.Id);
            EnsureInstallPathIsLocal(snapshot);
            var previous = Path.Combine(root, "previous-" + swap.Id);
            if (Directory.Exists(previous))
            {
                if (RecoverableAppVersion(role, previous) is null)
                    throw new IOException("ไฟล์รุ่นเดิมไม่ครบ กรุณาตรวจบันทึกการติดตั้ง");
                if (Directory.Exists(app))
                    MoveAppWithRetry(app, Path.Combine(snapshot, "app"), () => StopForRecovery(role, root));
                Directory.Move(previous, app);
            }
            else if (swap.HadApp && info.Active is null && !continueInstall)
                throw new IOException("หาไฟล์รุ่นเดิมที่กู้คืนได้ไม่พบ");

            if (role == "teacher" && swap.PreviousRoom is { } room)
            {
                var lab = Path.Combine(root, "lab");
                var previousLab = Path.Combine(root, room, "lab");
                EnsureInstallPathIsLocal(lab);
                EnsureInstallPathIsLocal(previousLab);
                if (Directory.Exists(previousLab))
                {
                    if (Directory.Exists(lab)) Directory.Move(lab, Path.Combine(snapshot, "lab"));
                    Directory.Move(previousLab, lab);
                }
            }
            foreach (var name in swap.Settings)
            {
                var saved = Path.Combine(snapshot, name);
                var current = Path.Combine(root, name);
                EnsureInstallPathIsLocal(saved);
                EnsureInstallPathIsLocal(current);
                var copy = Path.Combine(snapshot, name + ".restoring");
                EnsureInstallPathIsLocal(copy);
                File.Copy(saved, copy, overwrite: true);
                File.Move(copy, current, overwrite: true);
            }
            if (role == "teacher" && swap.Network is { } network)
            {
                var savedNetwork = Path.Combine(snapshot, "network.json");
                EnsureInstallPathIsLocal(savedNetwork);
                if (File.Exists(savedNetwork))
                {
                    try { RunPowerShell("restore", network, savedNetwork); }
                    catch (Exception error) when (error is IOException or TimeoutException
                        or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
                    { report(new(5, "กู้ข้อมูลห้องแล้ว แต่คืนกฎ Windows Firewall ไม่ครบ · " + error.Message)); }
                }
            }
            if (CompleteSwap(root, swap) is { } warning) report(new(5, warning));
        }
        else if (info.Active is null && FindLegacyRecovery(role, root) is { } legacy)
        {
            if (Directory.Exists(app))
            {
                var displaced = Path.Combine(root, "stage-" + Guid.NewGuid().ToString("N"));
                MoveAppWithRetry(app, displaced, () => StopForRecovery(role, root));
            }
            Directory.Move(legacy, app);
        }
        if (ReadPreparation(root) is { } stage)
        {
            RemoveOperationStage(root, stage);
            var download = stage + ".zip";
            EnsureInstallPathIsLocal(download);
            File.Delete(download);
        }
        return true;
    }

    private static void StopForRecovery(string role, string root)
    {
        if (role == "student") StopStudentSupervisor();
        StopInstalledApp(role, root, _ => { });
    }

    private static void RecoverBeforeStaging(string role, string root, Action<InstallProgress> report)
    {
        if (!InspectRecovery(role, root).Interrupted) return;
        using var teacher = role == "teacher" ? AcquireTeacherMaintenance() : null;
        using var student = role == "student" ? AcquireStudentMaintenance() : null;
        try { RecoverInterrupted(role, root, report); }
        finally { student?.ReleaseMutex(); }
    }

    internal static string? RestoreInterruptedInstallation(string role, Action<InstallProgress> report)
    {
        var root = RootFor(role);
        using var teacher = role == "teacher" ? AcquireTeacherMaintenance() : null;
        using var student = role == "student" ? AcquireStudentMaintenance() : null;
        try
        {
            if (!RecoverInterrupted(role, root, report, continueInstall: false))
                throw new InvalidOperationException("ไม่พบงานติดตั้งที่ต้องกู้คืน");
            report(new(70, "กำลังทดสอบเปิดโปรแกรมรุ่นเดิม"));
            VerifyAppStartup(role, ExecutableFor(role, App(root)));
            report(new(90, "กำลังตรวจทางลัดและข้อมูลรุ่นใน Windows"));
            if (role == "student") RegisterStudentGuard(replaceProgram: true);
            return CombineCleanupWarnings(UpdateShortcuts(role), RegisterInstalledProduct(role));
        }
        finally { student?.ReleaseMutex(); }
    }
}
