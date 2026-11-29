using System.Diagnostics;
using System.Security.Principal;
using Classroom.Client;

var sid = WindowsIdentity.GetCurrent().User!.Value;
using var onlyOne = new Mutex(true, $@"Local\ClassroomStudentSupervisor-{sid}", out var owner);
if (!owner) return 0;

var root = AppContext.BaseDirectory;
var appDirectory = Path.Combine(root, "app");
var configuration = Path.Combine(root, "student.json");
var log = new RuntimeJournal("Student", "supervisor");
log.Write("supervisor_started");
using var current = Process.GetCurrentProcess();
using var maintenance = new Mutex(false, $@"Local\ClassroomStudentMaintenance-{sid}");
var delay = 1500;
while (true)
{
    try
    {
        Process? child = null;
        bool launch = false;
        try { launch = maintenance.WaitOne(0); }
        catch (AbandonedMutexException) { launch = true; }
        if (launch)
        {
            try
            {
                var executable = ProductIdentity.Executable(appDirectory, ProductIdentity.Student, "Classroom.Student");
                var candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable));
                foreach (var process in candidates)
                {
                    try
                    {
                        if (child is null && process.SessionId == current.SessionId &&
                            string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                        {
                            child = process;
                            continue;
                        }
                    }
                    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    process.Dispose();
                }
                if (child is null && File.Exists(executable) && File.Exists(configuration))
                {
                    var start = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)! };
                    start.ArgumentList.Add(configuration);
                    child = Process.Start(start);
                    if (child is not null) log.Write("application_launched", child.Id);
                }
            }
            finally { maintenance.ReleaseMutex(); }
        }
        if (child is null) { Thread.Sleep(delay); continue; }
        using (child)
        {
            var started = Stopwatch.StartNew();
            child.WaitForExit();
            bool runningMaintenance;
            try
            {
                runningMaintenance = !maintenance.WaitOne(0);
                if (!runningMaintenance) maintenance.ReleaseMutex();
            }
            catch (AbandonedMutexException)
            {
                maintenance.ReleaseMutex();
                runningMaintenance = false;
            }
            bool interrupted = log.ForgetRun(child.Id);
            log.Write(runningMaintenance ? "application_stopped_for_maintenance" :
                interrupted ? "application_interrupted" : child.ExitCode != 0 ? "application_failed" : "application_exited",
                child.Id, child.ExitCode);
            delay = started.Elapsed.TotalSeconds > 45 ? 1500 : Math.Min(delay * 2, 15000);
        }
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
    {
        log.Write("supervisor_error", error: error);
        delay = Math.Min(delay * 2, 15000);
    }
    Thread.Sleep(delay);
}
