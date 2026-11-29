using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Classroom.Desktop;

var standaloneUpdate = typeof(GetWebViewVersion).Assembly.GetName().Name == "Classroom.StudentUpdate";
try
{
    var replaceLabRelay = !standaloneUpdate && args is ["--replace-labrelay-test-install"];
    var update = args is ["--update-installed"] || (standaloneUpdate && args.Length == 0);
    if (args.Length != 0 && !replaceLabRelay && !update)
        throw new ArgumentException("Unrecognized Classroom Student setup option.");
    var source = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    var destination = SafeBelow(local, "Programs", "ClassroomMvpStudent");
    if (source.Equals(destination, StringComparison.OrdinalIgnoreCase))
        throw new IOException("Open Setup from the original student folder.");
    foreach (var name in new[] { "student.json", "Classroom.Student.exe", "ffmpeg.exe", "hostfxr.dll", "WebView2Loader.dll" })
        if (!File.Exists(Path.Combine(source, name))) throw new FileNotFoundException($"The student folder is missing {name}.");
    if (File.Exists(Path.Combine(source, "credentials.json")))
        throw new IOException("Open Setup in the student folder.");
    var installed = Path.Combine(destination, "Classroom.Student.exe");
    if (replaceLabRelay)
    {
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(source, "student.json")));
        if (!string.Equals(local, @"C:\Users\labstudent\AppData\Local", StringComparison.OrdinalIgnoreCase) ||
            config.RootElement.GetProperty("deviceId").GetString() != "pc01")
            throw new IOException("This LabRelay replacement only applies to the reviewed student VM and PC01 package.");
    }
    using var setupLock = new Mutex(false, @"Local\ClassroomMvpStudentSetup");
    try
    {
        if (!setupLock.WaitOne(0)) throw new IOException("Classroom Student Setup is already running.");
    }
    catch (AbandonedMutexException) { }
    try
    {
        bool opened;
        if (update) opened = UpdatePackage(source, local, destination, installed);
        else
        {
            var running = FindPrograms("Classroom.Student", [installed]);
            foreach (var process in running) process.Dispose();
            if (running.Count != 0)
                throw new IOException("Close the installed Classroom Student before updating it.");
            CopyPackage(source, destination);
            if (replaceLabRelay) RetireLabRelay(local);
            RegisterShortcuts(installed);
            LegacyBrowserRegistration.Remove(local);
            opened = OpenForStudent(installed);
        }
        var result = opened ? "Classroom Student is installed and running." :
            "Classroom Student is installed and will open at the next Windows sign-in.";
        Console.WriteLine(result);
        if (standaloneUpdate && Environment.UserInteractive && !Console.IsOutputRedirected)
            NativeMethods.MessageBox(0, result, "Classroom Student Update", 0x40);
    }
    finally { setupLock.ReleaseMutex(); }
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    if (standaloneUpdate && Environment.UserInteractive && !Console.IsErrorRedirected)
        NativeMethods.MessageBox(0, error.Message, "Classroom Student Update", 0x10);
    return 1;
}

static bool UpdatePackage(string source, string local, string destination, string installed)
{
    using var current = Process.GetCurrentProcess();
    var launchPaths = new List<string> { installed, SafeBelow(source, "Classroom.Student.exe") };
    // A versioned package on the lab VM share can replace the previous portable copy.
    var sharedParent = Path.GetDirectoryName(source);
    if (string.Equals(sharedParent, @"\\vmware-host\Shared Folders\ClassroomStudent", StringComparison.OrdinalIgnoreCase))
        launchPaths.Add(SafeBelow(sharedParent!, "Classroom.Student.exe"));
    var id = Guid.NewGuid().ToString("N");
    var staging = SafeBelow(local, "Programs", $"ClassroomMvpStudent.update-{id}");
    var previous = SafeBelow(local, "Programs", $"ClassroomMvpStudent.previous-{id}");
    var oldSaved = false;
    var newInstalled = false;
    var stopped = false;
    var cleanup = true;
    List<Process> running = [];
    try
    {
        EnsureWebView(source);
        Console.WriteLine("Copying the new Classroom Student package...");
        var existingConfig = SafeBelow(destination, "student.json");
        CopyPackage(source, staging, File.Exists(existingConfig) ? existingConfig : null);

        running = FindStudentPrograms(launchPaths, Path.Combine(source, "student.json"), existingConfig);
        if (running.Any(process => !process.HasExited && process.SessionId != current.SessionId))
            throw new IOException("Close Classroom Student in the other Windows session before updating.");
        StopStudentPrograms(running, ref stopped);
        if (Directory.Exists(destination))
        {
            Directory.Move(destination, previous);
            oldSaved = true;
        }
        Directory.Move(staging, destination);
        newInstalled = true;
        RegisterShortcuts(installed);
        LegacyBrowserRegistration.Remove(local);
        return OpenForStudent(installed);
    }
    catch (Exception error)
    {
        try
        {
            if (newInstalled) Directory.Move(destination, staging);
            if (oldSaved) Directory.Move(previous, destination);
            if (stopped && File.Exists(installed)) OpenForStudent(installed);
        }
        catch (Exception rollback)
        {
            cleanup = false;
            throw new IOException($"{error.Message} The previous installation could not be restored: {rollback.Message}", error);
        }
        throw;
    }
    finally
    {
        foreach (var process in running) process.Dispose();
        if (cleanup && Directory.Exists(staging))
        {
            try { Directory.Delete(SafeBelow(local, "Programs", $"ClassroomMvpStudent.update-{id}"), recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}

static bool HasWebView(string source)
{
    var library = NativeLibrary.Load(SafeBelow(source, "WebView2Loader.dll"));
    try
    {
        var getVersion = Marshal.GetDelegateForFunctionPointer<GetWebViewVersion>(
            NativeLibrary.GetExport(library, "GetAvailableCoreWebView2BrowserVersionString"));
        var result = getVersion(0, out var version);
        Marshal.FreeCoTaskMem(version);
        return result >= 0 && version != 0;
    }
    finally { NativeLibrary.Free(library); }
}

static void EnsureWebView(string source)
{
    if (HasWebView(source)) return;
    var path = SafeBelow(source, "support", "MicrosoftEdgeWebView2RuntimeInstallerX64.exe");
    var checksum = SafeBelow(source, "support", "webview2.sha256");
    if (!File.Exists(path) || !File.Exists(checksum))
        throw new FileNotFoundException("Install Microsoft Edge WebView2 Runtime or open Setup from the complete VM package.");
    using (var input = File.OpenRead(path))
    {
        var hash = Convert.ToHexString(SHA256.HashData(input));
        if (!hash.Equals(File.ReadAllText(checksum).Trim(), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The WebView2 installer does not match the verified package.");
    }
    Console.WriteLine("Installing Microsoft Edge WebView2 Runtime...");
    var info = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true };
    info.ArgumentList.Add("/silent");
    info.ArgumentList.Add("/install");
    using var process = Process.Start(info) ?? throw new IOException("Could not open the WebView2 installer.");
    if (!process.WaitForExit(180000) || !HasWebView(source))
        throw new IOException("WebView2 Runtime did not finish installing.");
}

static string SafeBelow(string root, params string[] segments)
{
    if (!Path.IsPathFullyQualified(root) || segments.Length == 0)
        throw new IOException("Expected a Windows user profile folder and a relative application path.");
    var absoluteRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    var current = absoluteRoot;
    foreach (var part in segments)
    {
        if (string.IsNullOrEmpty(part) || Path.GetFileName(part) != part || part is "." or "..")
            throw new IOException("Unexpected application path segment.");
        current = Path.Combine(current, part);
        CheckNoRedirect(current);
    }
    var full = Path.GetFullPath(current);
    if (!full.StartsWith(absoluteRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        throw new IOException("The destination is outside the reviewed Windows folder.");
    return full;
}

static void CheckNoRedirect(string path)
{
    if (Path.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
        throw new IOException($"A folder or file is redirected: {path}");
}

static void CopyPackage(string source, string target, string? existingConfig = null)
{
    Directory.CreateDirectory(target);
    foreach (var file in Directory.EnumerateFiles(source))
    {
        var name = Path.GetFileName(file);
        if (name.StartsWith("Classroom.StudentSetup.", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Classroom.BrowserHost.", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("SLC LabLink Browser Host", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Classroom.StudentUpdate.exe", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Install-Student.", StringComparison.OrdinalIgnoreCase)) continue;
        CheckNoRedirect(file);
        var destination = SafeBelow(target, name);
        var payload = existingConfig is not null && name.Equals("student.json", StringComparison.OrdinalIgnoreCase)
            ? existingConfig : file;
        File.Copy(payload, destination, overwrite: true);
    }
}

static List<Process> FindStudentPrograms(IReadOnlyCollection<string> known, string sourceConfig, string installedConfig)
{
    // Include portable copies opened from another folder only when they belong to the same station.
    var sourceStation = ReadStationIdentity(sourceConfig);
    var installedStation = ReadStationIdentity(installedConfig);
    return FindPrograms("Classroom.Student", known, path =>
    {
        var folder = Path.GetDirectoryName(path);
        if (folder is null || !File.Exists(Path.Combine(folder, "Classroom.Student.dll"))) return false;
        return ReadStationIdentity(Path.Combine(folder, "student.json")) is { } station &&
            (station == sourceStation || station == installedStation);
    });
}

static void StopStudentPrograms(List<Process> running, ref bool stopped)
{
    if (running.Count > 0)
        Console.WriteLine($"Closing {running.Count} existing Classroom Student instance(s)...");
    foreach (var process in running.Where(process => !process.HasExited))
    {
        try
        {
            process.Kill();
            stopped = true;
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        if (!process.WaitForExit(5000)) throw new IOException("Classroom Student did not close.");
    }
}

static (string DeviceId, string DeviceKey)? ReadStationIdentity(string path)
{
    try
    {
        using var input = File.OpenRead(path);
        using var config = JsonDocument.Parse(input);
        var root = config.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("deviceId", out var id) && id.ValueKind == JsonValueKind.String &&
            root.TryGetProperty("deviceKey", out var key) && key.ValueKind == JsonValueKind.String &&
            id.GetString() is { Length: > 0 } deviceId && key.GetString() is { Length: > 0 } deviceKey)
            return (deviceId, deviceKey);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
    return null;
}

static List<Process> FindPrograms(string name, IReadOnlyCollection<string> allowed, Func<string, bool>? isStationCopy = null)
{
    var matches = new List<Process>();
    foreach (var process in Process.GetProcessesByName(name))
    {
        try
        {
            if (process.MainModule?.FileName is { } path &&
                (allowed.Contains(path, StringComparer.OrdinalIgnoreCase) || isStationCopy?.Invoke(path) == true))
            {
                matches.Add(process);
                continue;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        process.Dispose();
    }
    return matches;
}

static void RetireLabRelay(string local)
{
    var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
    var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
    if (File.Exists(SafeBelow(startup, "LabRelay Teacher.lnk")) ||
        File.Exists(SafeBelow(programs, "LabRelay", "LabRelay Teacher.lnk")))
        throw new IOException("The old LabRelay files are shared with a teacher installation.");
    var oldRoot = SafeBelow(local, "Programs", "LabRelay");
    string[] versions = ["0.2.9", "0.2.10", "0.2.11"];
    var folders = versions.Select(version => SafeBelow(oldRoot, version))
        .Where(folder => File.Exists(SafeBelow(folder, "LabRelay.exe"))).ToArray();
    var binaries = folders.Select(folder => SafeBelow(folder, "LabRelay.exe")).ToArray();
    var shortcuts = new[]
    {
        (Path: SafeBelow(startup, "LabRelay Student.lnk"), Backup: "Startup-LabRelay-Student.lnk"),
        (Path: SafeBelow(programs, "LabRelay", "LabRelay Student.lnk"), Backup: "StartMenu-LabRelay-Student.lnk")
    }.Where(item => File.Exists(item.Path)).ToArray();
    dynamic shell = ComObject("WScript.Shell");
    foreach (var link in shortcuts)
    {
        string target = shell.CreateShortcut(link.Path).TargetPath;
        if (!binaries.Contains(target, StringComparer.OrdinalIgnoreCase))
            throw new IOException($"The existing LabRelay Student shortcut points to a different installation: {link.Path}");
    }
    foreach (var folder in folders) VerifyTree(folder);
    if (folders.Length == 0 && shortcuts.Length == 0) return;

    var backup = SafeBelow(local, "ClassroomMvp", $"Retired-LabRelay-{Guid.NewGuid():N}");
    Directory.CreateDirectory(backup);
    var running = FindPrograms("LabRelay", binaries);
    try
    {
        // The older, reviewed process is the parent supervisor for this per-user client.
        foreach (var process in running.OrderBy(ProcessAge))
        {
            if (process.HasExited) continue;
            try { process.Kill(); }
            catch (InvalidOperationException) when (process.HasExited) { }
            if (!process.WaitForExit(5000)) throw new IOException("A LabRelay Student process is still running.");
        }
    }
    finally { foreach (var process in running) process.Dispose(); }
    var restarted = FindPrograms("LabRelay", binaries);
    foreach (var process in restarted) process.Dispose();
    if (restarted.Count != 0) throw new IOException("LabRelay Student was restarted by a separate supervisor.");

    foreach (var link in shortcuts) File.Move(link.Path, SafeBelow(backup, link.Backup));
    foreach (var folder in folders) Directory.Move(folder, SafeBelow(backup, Path.GetFileName(folder)));
    Console.WriteLine($"LabRelay Student removed from active programs and startup. Backup: {backup}");
}

static DateTime ProcessAge(Process process)
{
    try { return process.StartTime; }
    catch (InvalidOperationException) { return DateTime.MaxValue; }
}

static void VerifyTree(string root)
{
    var pending = new Stack<string>();
    pending.Push(root);
    while (pending.TryPop(out var folder))
    {
        CheckNoRedirect(folder);
        foreach (var child in Directory.EnumerateFileSystemEntries(folder))
        {
            CheckNoRedirect(child);
            if (Directory.Exists(child)) pending.Push(child);
        }
    }
}

static dynamic ComObject(string id) => Activator.CreateInstance(
    Type.GetTypeFromProgID(id, throwOnError: true)!) ??
    throw new InvalidOperationException($"Could not create {id}.");

static void RegisterShortcuts(string exe)
{
    dynamic shell = ComObject("WScript.Shell");
    foreach (var place in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.Startup })
    {
        var folder = Environment.GetFolderPath(place);
        Directory.CreateDirectory(folder);
        dynamic shortcut = shell.CreateShortcut(SafeBelow(folder, "Classroom Student.lnk"));
        shortcut.TargetPath = exe;
        shortcut.WorkingDirectory = Path.GetDirectoryName(exe);
        shortcut.Save();
    }
}

static bool OpenForStudent(string exe)
{
    using var current = Process.GetCurrentProcess();
    var explorer = Process.GetProcessesByName("explorer");
    try
    {
        if (explorer.Any(process => process.SessionId == current.SessionId))
        {
            using var launched = Process.Start(new ProcessStartInfo(exe)
                { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) })
                ?? throw new IOException("Could not start Classroom Student.");
            if (launched.WaitForExit(2200))
                throw new IOException($"Classroom Student closed after startup (exit code {launched.ExitCode}).");
            return true;
        }
    }
    finally { foreach (var process in explorer) process.Dispose(); }

    return false;
}

[UnmanagedFunctionPointer(CallingConvention.Winapi)]
internal delegate int GetWebViewVersion(nint browserExecutableFolder, out nint version);

internal static class NativeMethods
{
    [DllImport("user32.dll", EntryPoint = "MessageBoxW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    internal static extern int MessageBox(nint owner, string text, string title, uint style);
}
