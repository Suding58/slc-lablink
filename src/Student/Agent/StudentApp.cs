using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Classroom.Client;
using Classroom.Desktop;
using Forms = System.Windows.Forms;

namespace Classroom.Student;

internal sealed class StudentApp : Avalonia.Application
{
    internal static AgentConfig Config { get; set; } = null!;
    internal static string ConfigurationPath { get; set; } = "";
    internal static SetupLaunchProbe? Probe { get; set; }
    internal static EventWaitHandle? ActivationRequest { get; set; }
    internal static bool PreviousRunInterrupted { get; set; }
    internal static bool RuntimeLogged { get; set; }
    private static Action? openSettings;
    private static Action? stopCurrent;

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(DesktopTheme.InputStyles());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (Probe is null)
            {
                desktop.ShutdownRequested += (_, _) => Program.Journal.Write("windows_shutdown_requested");
                var hotkey = new StationHotkey(Forms.Keys.F11, () => Dispatcher.UIThread.Post(() => openSettings?.Invoke()));
                desktop.Exit += (_, _) => { hotkey.Dispose(); stopCurrent?.Invoke(); };
            }
            if (Config.PendingPairing is null)
                StartConnected(desktop, Config);
            else if (Probe is { } probe)
            {
                // Check the same startup UI as a normal launch without uncovering the installer or sending a live request.
                _ = new StudentRoomWaitWindow(Config, _ => { });
                Dispatcher.UIThread.Post(() => { probe.Ready(); desktop.Shutdown(); });
            }
            else
                StartWaiting(desktop, Config);
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static void StartWaiting(IClassicDesktopStyleApplicationLifetime desktop, AgentConfig initial)
    {
        RegisteredWaitHandle? activation = null;
        var waiting = new StudentRoomWaitWindow(initial, profile =>
        {
            activation?.Unregister(null);
            Config = profile;
            if (profile.PendingPairing is null) StartConnected(desktop, profile);
            else StartWaiting(desktop, profile);
        });
        if (ActivationRequest is { } request)
            activation = ThreadPool.RegisterWaitForSingleObject(request, (_, _) => Dispatcher.UIThread.Post(waiting.ShowWaiting),
                null, Timeout.Infinite, false);
        openSettings = waiting.ShowSettings;
        stopCurrent = () => { activation?.Unregister(null); waiting.StopWaiting(); };
        Dispatcher.UIThread.Post(waiting.ShowWaiting);
    }

    private static void StartConnected(IClassicDesktopStyleApplicationLifetime desktop, AgentConfig initial)
    {
        var home = new StudentHomeWindow(initial);
        StudentWindow? agent = null;
        var activation = ActivationRequest is { } request
            ? ThreadPool.RegisterWaitForSingleObject(request, (_, _) => home.ShowHome(), null, Timeout.Infinite, false)
            : null;
        void StartRuntime()
        {
            var runtime = new Thread(() =>
            {
                try
                {
                    var configuration = initial;
                    (StudentSession? Session, bool Guest, bool DesktopLocked)? identity = null;
                    while (true)
                    {
                        using var context = new Forms.ApplicationContext();
                        using var student = new StudentWindow(configuration, home, Probe is not null);
                        if (identity is { } previous) student.RestoreIdentity(previous);
                        agent = student;
                        student.StartAgent();
                        if (Probe is { } probe)
                        {
                            probe.Ready();
                            student.StopAgent();
                            Dispatcher.UIThread.Post(() => desktop.Shutdown());
                            break;
                        }
                        Forms.Application.Run(context);
                        if (student.NextConfiguration is not { } next) break;
                        if (next.PendingPairing is not null)
                        {
                            Dispatcher.UIThread.Post(() =>
                            {
                                activation?.Unregister(null);
                                home.CloseForRoomChange();
                                Config = next;
                                StartWaiting(desktop, next);
                            }, DispatcherPriority.Background);
                            break;
                        }
                        configuration = next;
                        identity = student.NextIdentity;
                        home.ChangeConfiguration(next, preserveIdentity: identity is not null);
                    }
                }
                catch (Exception error)
                {
                    if (Probe is { } probe)
                    {
                        probe.Failed(error);
                        Dispatcher.UIThread.Post(() => desktop.Shutdown(1));
                    }
                    else
                    {
                        Program.Journal.Write("agent_error", error: error);
                        home.AgentUnavailable(error.Message);
                    }
                }
            }) { IsBackground = true, Name = "Student Windows services" };
            runtime.SetApartmentState(ApartmentState.STA);
            runtime.Start();
        }
        Dispatcher.UIThread.Post(StartRuntime);
        openSettings = home.ShowSettings;
        stopCurrent = () =>
        {
            activation?.Unregister(null);
            agent?.StopAgent();
        };
    }
}
