using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Classroom.Client;
using Classroom.Desktop;
using Microsoft.Web.WebView2.Core;

namespace Classroom.Teacher;

internal static class Program
{
    internal static RuntimeJournal Journal { get; } = new("Teacher");

    [STAThread]
    public static int Main(string[] args)
    {
        var probe = SetupLaunchProbe.Parse(args);
        using var session = probe is null ? Journal.Begin() : null;
        try
        {
            WindowsTaskbar.Initialize("Teacher");
            var code = AppBuilder.Configure<TeacherApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
            if (session is not null) session.ExitCode = code;
            return code;
        }
        catch (Exception error)
        {
            if (probe is not null) probe.Failed(error);
            else
            {
                if (session is not null) session.ExitCode = 1;
                Journal.Write("application_error", error: error);
                throw;
            }
            return 1;
        }
    }
}

internal sealed class TeacherApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme
        {
            Palettes =
            {
                [ThemeVariant.Light] = new ColorPaletteResources { Accent = Color.Parse("#315BD9") },
                [ThemeVariant.Dark] = new ColorPaletteResources { Accent = Color.Parse("#6D9DFF") }
            }
        });
        Styles.Add(DesktopTheme.InputStyles());
        Styles.Add(new StyleInclude(new Uri("avares://Classroom.Teacher"))
        {
            Source = new Uri("avares://Avalonia.Controls.DataGrid/Themes/Fluent.xaml")
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (SetupLaunchProbe.Parse(desktop.Args ?? []) is { } probe)
            {
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                Dispatcher.UIThread.Post(() => _ = VerifyStartup(desktop, probe));
            }
            else
            {
                var window = new MainWindow();
                window.Closing += (_, args) => Program.Journal.Write(
                    args.CloseReason == WindowCloseReason.WindowClosing && !args.IsProgrammatic ? "window_closed_by_user" : "window_close_requested",
                    reason: args.CloseReason.ToString());
                desktop.ShutdownRequested += (_, _) => Program.Journal.Write("windows_shutdown_requested");
                desktop.MainWindow = window;
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static async Task VerifyStartup(IClassicDesktopStyleApplicationLifetime desktop, SetupLaunchProbe probe)
    {
        int exitCode = 0;
        try
        {
            var config = Config.Read(desktop.Args ?? [], "teacher.json");
            using var api = TeacherServer.CreateApi(config);
            using var server = config.LocalHost is null ? null : new TeacherServer();
            if (config.LocalHost is { } settings)
                await server!.Start(api, settings, CancellationToken.None, TeacherServer.DynamicLan(config));

            var window = new MainWindow { ShowInTaskbar = false, ShowActivated = false };
            try
            {
                var handle = window.TryGetPlatformHandle()?.Handle ?? throw new InvalidOperationException("สร้างหน้าต่างทดสอบไม่ได้");
                var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: probe.BrowserFolder);
                var controller = await environment.CreateCoreWebView2ControllerAsync(handle);
                try
                {
                    controller.IsVisible = false;
                    _ = new PlayerBridge(controller.CoreWebView2, api.Origin, config.CertificateSha256);
                }
                finally { controller.Close(); }
            }
            finally { window.Close(); }
            probe.Ready();
        }
        catch (Exception error) { probe.Failed(error); exitCode = 1; }
        desktop.Shutdown(exitCode);
    }
}
