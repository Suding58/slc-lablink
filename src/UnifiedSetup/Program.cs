using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Classroom.Client;
using System.Text.Json;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClassroomSetupPreview;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
#if STATION_UPDATER
        return args is [var id, var version] && Guid.TryParseExact(id, "D", out var command) &&
            LanRelease.IsThreePartVersion(version) && !Installer.IsAdmin
            ? StationLanUpdate.Run(command, version) : 2;
#else
        if (args is ["--student-operation", var worker])
        {
            try { return StudentOperations.RunWorker(worker); }
            catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException) { return 1; }
        }
        // Bundle inspection is read-only. The installer UI and public maintenance commands require UAC.
        if (args is ["--verify-bundle", _]) return RunSetup(args);
        if (!Installer.IsAdmin) return RelaunchForAdministration(args);
        return RunExclusiveSetup(() => RunSetup(args), args.Length == 0);
#endif
    }

    internal static int RunExclusiveSetup(Func<int> run, bool interactive)
    {
        Mutex mutex;
        try { mutex = new Mutex(false, @"Global\SLC.LabLink.Setup"); }
        catch (UnauthorizedAccessException) { return SetupAlreadyRunning(interactive); }
        using (mutex)
        {
            try
            {
                if (!mutex.WaitOne(0)) return SetupAlreadyRunning(interactive);
            }
            catch (AbandonedMutexException) { } // Ownership passes to this instance after a crash.

            try { return run(); }
            finally { mutex.ReleaseMutex(); }
        }
    }

    private static int SetupAlreadyRunning(bool interactive)
    {
        if (interactive)
            MessageBoxW(0, "ตัวติดตั้ง SLC LabLink เปิดอยู่แล้ว กรุณากลับไปที่หน้าต่างเดิมและรอให้ทำงานเสร็จ",
                ProductIdentity.Setup, 0x10040); // MB_SETFOREGROUND | MB_ICONINFORMATION
        return 1618; // ERROR_INSTALL_ALREADY_RUNNING
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint owner, string message, string caption, uint type);

    private static int RunSetup(string[] args)
    {
        if (args.Length != 0)
        {
            try
            {
                switch (args)
                {
                    case ["--verify-bundle", var report]:
                        File.WriteAllText(report, Installer.VerifyBundle());
                        return 0;
                    case ["--install-student", var profile]:
                        var activated = StationEnrollment.ActivateImportedProfile(Installer.ReadStation(profile)).GetAwaiter().GetResult();
                        StudentOperations.Run(new("install", activated), _ => { }).GetAwaiter().GetResult();
                        return 0;
                    case ["--install-teacher", var settings]:
                        Installer.InstallTeacher(JsonSerializer.Deserialize<NetworkChoice>(Decode(settings))
                            ?? throw new InvalidDataException("Missing network settings."), _ => { });
                        return 0;
                    case ["--publish-lan"]:
                        Installer.PublishInstalledReleases();
                        return 0;
                    case ["--check-readiness", "teacher" or "student", var path]:
                        File.WriteAllText(path, JsonSerializer.Serialize(Installer.CheckReadiness(args[1], null, args[1] == "teacher",
                            checkInstallerElevation: true)));
                        return 0;
                    case ["--repair", "teacher" or "student"]:
                        if (args[1] == "student")
                            StudentOperations.Run(new("repair"), _ => { }).GetAwaiter().GetResult();
                        else Installer.Repair("teacher", _ => { });
                        return 0;
                    case ["--update", "student"]:
                    case ["--update", "teacher"]:
                        var role = args[1];
                        var release = Installer.CheckRelease(role).GetAwaiter().GetResult();
                        if (release is not null)
                        {
                            if (role == "student")
                                StudentOperations.Run(new("update", Release: release), _ => { }).GetAwaiter().GetResult();
                            else Installer.Update(role, release, _ => { }).GetAwaiter().GetResult();
                        }
                        return 0;
                    default:
                        return 2;
                }
            }
            catch (Exception error)
            {
                var file = Path.Combine(Path.GetTempPath(), "Classroom.Setup.error.txt");
                File.WriteAllText(file, error.Message);
                return 1;
            }
        }
        // Explorer identifies this standalone wizard by its executable and uses the embedded icon.
        AppBuilder.Configure<SetupApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    private static int RelaunchForAdministration(string[] arguments)
    {
        var executable = Environment.ProcessPath ?? throw new IOException("ไม่พบไฟล์ตัวติดตั้ง");
        var elevation = new ProcessStartInfo(executable)
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.CurrentDirectory
        };
        foreach (var argument in arguments) elevation.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(elevation);
            if (process is null) return 1;
            if (arguments.Length == 0) return 0;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { return error.NativeErrorCode; }
    }

    internal static string Encode(string value) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value));
    private static string Decode(string value) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value));
}

internal sealed class SetupApp : Application
{
    internal static FluentTheme InstallerTheme() => new()
    {
        Palettes =
        {
            [ThemeVariant.Light] = new ColorPaletteResources { Accent = Color.Parse("#315BD9") },
            [ThemeVariant.Dark] = new ColorPaletteResources { Accent = Color.Parse("#6D9DFF") }
        }
    };

    public override void Initialize()
    {
        Styles.Add(InstallerTheme());
        Styles.Add(Classroom.Desktop.DesktopTheme.InputStyles());
    }
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new SetupWindow();
        base.OnFrameworkInitializationCompleted();
    }
}
