using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Classroom.Client;
using Microsoft.Win32.SafeHandles;

namespace ClassroomSetupPreview;

internal sealed record StudentOperation(string Kind, AgentConfig? Profile = null, bool KeepLocalData = false, LanRelease? Release = null,
    bool DeferStart = false);

internal static class StudentOperations
{
    private sealed record Reply(InstallProgress? Progress = null, string? Warning = null, string? Error = null, SetupFailure? Failure = null);
    private const string PipePrefix = "SLCLabLink-StudentMaintenance-";
    private static readonly Guid LocalAppData = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
    private static readonly Guid DesktopFolder = new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
    private static readonly Guid ShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<string> DesktopLocal = new(() => KnownFolder(LocalAppData));

    private static string KnownFolder(Guid folder)
    {
        using var token = DesktopToken();
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(in folder, 0, token, out var path));
        try { return Marshal.PtrToStringUni(path) ?? throw new IOException("ไม่พบโฟลเดอร์ของบัญชี Windows ที่กำลังใช้งาน"); }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    internal static string StudentLocal => Installer.IsAdmin ? DesktopLocal.Value :
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    internal static string InteractiveDesktop => KnownFolder(DesktopFolder);

    internal static Task<string?> StartInstalled() => Run(new("start"), _ => { });

    internal static async Task<string?> Run(StudentOperation operation, Action<InstallProgress> report)
    {
        using var owner = WindowsIdentity.GetCurrent();
        using var token = DesktopToken();
        using var account = new WindowsIdentity(token.DangerousGetHandle());
        var accountSid = account.User ?? throw new IOException("ระบุบัญชี Windows ที่ใช้ประจำเครื่องไม่ได้");
        if (new WindowsPrincipal(account).IsInRole(WindowsBuiltInRole.Administrator))
            throw new IOException("เปิดตัวติดตั้งจากบัญชี Windows ที่ใช้ประจำเครื่อง ซึ่งทำงานด้วยสิทธิ์ปกติ");
        var id = Guid.NewGuid().ToString("N");
        var name = PipePrefix + id;
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(owner.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        bool separateAccount = !owner.User!.Equals(accountSid);
        if (separateAccount)
            security.AddAccessRule(new PipeAccessRule(accountSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        using var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
        report(new(2, "กำลังเปิดตัวช่วยติดตั้งในบัญชี Windows ที่ใช้ประจำเครื่อง"));
        using var executable = WorkerFile.Prepare(Environment.ProcessPath ?? throw new IOException("ไม่พบไฟล์ตัวติดตั้ง"), separateAccount);
        try { await StartWorkerFromDesktop(executable.Path, id).ConfigureAwait(false); }
        catch (TimeoutException error) { throw new IOException("Windows Explorer ใช้เวลานานเกินไปในการเปิดตัวช่วยติดตั้ง", error); }
        using var connectLimit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await pipe.WaitForConnectionAsync(connectLimit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            throw new IOException("ตัวช่วยติดตั้งไม่ได้ตอบกลับจากบัญชี Windows ที่ใช้ประจำเครื่องภายใน 30 วินาที");
        }
        using var worker = AuthenticateWorker(pipe, executable.Path, accountSid);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(operation, Wire)).ConfigureAwait(false);
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            var reply = JsonSerializer.Deserialize<Reply>(line, Wire) ?? throw new IOException("ตัวติดตั้งไม่ได้รับผลการทำงาน");
            if (reply.Progress is { } progress) report(progress);
            else
            {
                worker.WaitForExit(5000);
                if (reply.Error is { } error) throw new StudentOperationFailed(error, reply.Failure);
                if (operation.Kind is "install" or "repair" or "recover")
                {
                    string? networkWarning = null;
                    try
                    {
                        report(new(98, "กำลังตั้งค่าการค้นหาห้องผ่าน LAN"));
                        Installer.InstallStudentDiscoveryRule();
                    }
                    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or
                        InvalidOperationException or COMException or Win32Exception)
                    {
                        networkWarning = "เปิดรับการค้นหาจากผู้ดูแลไม่สำเร็จ · " + failure.Message;
                    }
                    try
                    {
                        report(new(98, "กำลังตั้งค่าบริการ Windows Firewall"));
                        var serviceStatus = Installer.InstallStudentFirewall(
                            operation.Profile ?? Installer.ReadInstalledStudentConfiguration(), accountSid.Value);
                        report(new(99, serviceStatus));
                    }
                    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException or
                        System.Security.SecurityException
                        or Win32Exception or System.ServiceProcess.TimeoutException)
                    {
                        var warning = "ตั้งค่าบริการ Windows Firewall ไม่สำเร็จ · " + failure.Message;
                        networkWarning = networkWarning is null ? warning : networkWarning + "\n" + warning;
                    }
                    report(new(99, "กำลังติดตั้ง SLC LabLink Update Service และตรวจลายเซ็นผู้เผยแพร่"));
                    Installer.InstallUpdateService(accountSid.Value);
                    if (networkWarning is not null)
                        return reply.Warning is null ? networkWarning : reply.Warning + "\n" + networkWarning;
                }
                return reply.Warning;
            }
        }
        throw new IOException("ตัวช่วยติดตั้งปิดก่อนรายงานผล");
    }

    internal static int RunWorker(string id)
    {
        if (Installer.IsAdmin || !Guid.TryParseExact(id, "N", out _)) return 2;
        using var pipe = new NamedPipeClientStream(".", PipePrefix + id, PipeAccessRights.ReadWrite, PipeOptions.None,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        pipe.Connect(30000);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        void Send(Reply reply) => writer.WriteLine(JsonSerializer.Serialize(reply, Wire));
        void Report(InstallProgress progress) => Send(new Reply(Progress: progress));
        try
        {
            var line = reader.ReadLine() ?? throw new IOException("ไม่พบงานติดตั้ง");
            var job = JsonSerializer.Deserialize<StudentOperation>(line, Wire);
            var warning = job switch
            {
                { Kind: "install", Profile: { } profile } => Installer.InstallStudent(profile, Report, job.KeepLocalData, job.DeferStart),
                { Kind: "update", Release: { } release } => Installer.Update("student", release, Report, job.DeferStart).GetAwaiter().GetResult(),
                { Kind: "repair" } => Installer.Repair("student", Report, job.DeferStart),
                { Kind: "recover" } => Installer.RestoreInterruptedInstallation("student", Report),
                { Kind: "start" } => Installer.StartStudentSupervisor(),
                _ => throw new InvalidDataException("ประเภทงานติดตั้งไม่ถูกต้อง")
            };
            Send(new Reply(Warning: warning));
            return 0;
        }
        catch (Exception error)
        {
            Send(new Reply(Error: error.Message, Failure: SetupFailure.From(error)));
            return 1;
        }
    }

    private static SafeAccessTokenHandle DesktopToken()
    {
        var window = GetShellWindow();
        if (window == 0 || GetWindowThreadProcessId(window, out var processId) == 0)
            throw new IOException("ไม่พบบัญชี Windows ที่เปิดเดสก์ท็อปอยู่");
        using var process = OpenProcess(0x1000, false, processId);
        if (process.IsInvalid || !OpenProcessToken(process, 0x000A, out var current))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using (current)
        {
            // The desktop token identifies the Windows account and its profile.
            if (!DuplicateTokenEx(current, 0x000E, 0, 2, 1, out var duplicate))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return duplicate;
        }
    }

    private static Task StartWorkerFromDesktop(string file, string id)
    {
        const int desktopWindow = 8, returnDispatch = 1;
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shellThread = new Thread(() =>
        {
            try
            {
                // The desktop Explorer already belongs to the interactive user.
                dynamic windows = Activator.CreateInstance(Type.GetTypeFromCLSID(ShellWindows, throwOnError: true)!)!;
                int handle = 0;
                dynamic? desktop = windows.FindWindowSW(0, null, desktopWindow, out handle, returnDispatch);
                if (desktop is null || handle == 0)
                    throw new IOException("ไม่พบ Windows Explorer ของบัญชีที่ใช้ประจำเครื่อง");
                desktop.Document.Application.ShellExecute(file, $"--student-operation {id}", Path.GetDirectoryName(file), "open", 0);
                launched.SetResult();
            }
            catch (Exception error)
            {
                launched.SetException(new IOException($"Windows Explorer เปิดตัวช่วยติดตั้งไม่ได้ (0x{error.HResult:X8}) · {error.Message}", error));
            }
        }) { IsBackground = true };
        shellThread.SetApartmentState(ApartmentState.STA);
        shellThread.Start();
        return launched.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static Process AuthenticateWorker(NamedPipeServerStream pipe, string file, SecurityIdentifier account)
    {
        const string mismatch = "การเชื่อมต่อกับตัวช่วยติดตั้งไม่ตรงกับบัญชี Windows ที่ใช้ประจำเครื่อง";
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint connected) ||
            !ProcessIdToSessionId(connected, out uint session) ||
            !ProcessIdToSessionId((uint)Environment.ProcessId, out uint currentSession) || session != currentSession)
            throw new IOException(mismatch);
        using var process = OpenProcess(0x1000, false, connected);
        if (process.IsInvalid || !OpenProcessToken(process, 0x000A, out var token))
            throw new IOException(mismatch);
        using (token)
        using (var caller = new WindowsIdentity(token.DangerousGetHandle()))
        {
            var size = 32768;
            var image = new StringBuilder(size);
            if (caller.User is not { } user || !account.Equals(user) ||
                new WindowsPrincipal(caller).IsInRole(WindowsBuiltInRole.Administrator) ||
                !QueryFullProcessImageNameW(process, 0, image, ref size) ||
                !string.Equals(image.ToString(), file, StringComparison.OrdinalIgnoreCase))
                throw new IOException(mismatch);
        }
        return Process.GetProcessById((int)connected);
    }

    private sealed class WorkerFile(string path, string? temporaryDirectory = null) : IDisposable
    {
        public string Path { get; } = path;

        public static WorkerFile Prepare(string source, bool separateAccount)
        {
            if (!separateAccount && !source.StartsWith(@"\\", StringComparison.Ordinal) &&
                new DriveInfo(System.IO.Path.GetPathRoot(source)!).DriveType != DriveType.Network)
                return new WorkerFile(source);

            // A share or another user's directory may be unavailable to the desktop account.
            // Program Files gives the student read/execute access to this temporary copy.
            var directory = Directory.CreateDirectory(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "SLC LabLink Setup " + Guid.NewGuid().ToString("N"))).FullName;
            var staged = new WorkerFile(System.IO.Path.Combine(directory, "SLC LabLink Setup.exe"), directory);
            try
            {
                File.Copy(source, staged.Path);
                File.SetAttributes(staged.Path, FileAttributes.Normal);
                return staged;
            }
            catch
            {
                staged.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (temporaryDirectory is null) return;
            try
            {
                File.Delete(Path);
                Directory.Delete(temporaryDirectory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint rights, bool inherit, uint pid);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process,
        uint rights, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool DuplicateTokenEx(SafeAccessTokenHandle current,
        uint rights, nint attributes, int impersonation, int type, out SafeAccessTokenHandle token);
    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath(in Guid folder, uint flags,
        SafeAccessTokenHandle token, out nint path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder file, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,
        out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ProcessIdToSessionId(uint pid, out uint session);
}
