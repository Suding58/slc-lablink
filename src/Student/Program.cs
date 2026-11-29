using Classroom.Client;
using Avalonia;
using System.Security.Principal;

namespace Classroom.Student;

static class Program
{
    internal static RuntimeJournal Journal { get; } = new("Student");

    /// <summary>
    ///  The main entry point for the application.
    /// </summary>
    [STAThread]
    static int Main()
    {
        // To customize application configuration such as set high DPI settings or default font,
        // see https://aka.ms/applicationconfiguration.
        WindowsTaskbar.Initialize("Student");
        ApplicationConfiguration.Initialize();
        var arguments = Environment.GetCommandLineArgs()[1..];
        var probe = SetupLaunchProbe.Parse(arguments);
        if (probe is not null) System.Windows.Forms.Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        using var identity = WindowsIdentity.GetCurrent();
        var sessionName = $@"Local\SLCLabLinkStudent-{identity.User!.Value}";
        using var activation = probe is null ? new EventWaitHandle(false, EventResetMode.AutoReset, sessionName + "-open") : null;
        using var runtime = probe is null ? new Mutex(false, sessionName + "-runtime") : null;
        if (runtime is not null && !Acquire(runtime))
        {
            activation!.Set();
            return 0;
        }
        using var session = probe is null ? Journal.Begin() : null;
        StudentApp.PreviousRunInterrupted = session?.Interrupted == true;
        try
        {
            var config = Config.Read(arguments, "student.json");
            if (config.PendingPairing is null && (config.DeviceId is not { Length: > 0 } || config.DeviceKey is not { Length: > 0 }))
                throw new InvalidDataException("Student configuration requires a device ID and key.");
            StudentApp.Config = config;
            StudentApp.ConfigurationPath = Path.GetFullPath(arguments.Length == 0 ?
                Path.Combine(AppContext.BaseDirectory, "student.json") : arguments[0]);
            StudentApp.Probe = probe;
            StudentApp.ActivationRequest = activation;
            var result = AppBuilder.Configure<StudentApp>().UsePlatformDetect()
                .StartWithClassicDesktopLifetime(arguments, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
            if (session is not null) session.ExitCode = result;
            return result;
        }
        catch (Exception error)
        {
            if (probe is not null) probe.Failed(error);
            else
            {
                if (session is not null) session.ExitCode = 1;
                Journal.Write("application_error", error: error);
                MessageBox.Show(error.Message, $"{ProductIdentity.Name} · ผู้ใช้", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return 1;
        }
        finally { runtime?.ReleaseMutex(); }
    }

    private static bool Acquire(Mutex runtime)
    {
        try { return runtime.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }
}
