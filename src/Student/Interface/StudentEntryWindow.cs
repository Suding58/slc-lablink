using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Classroom.Client;
using Classroom.Desktop;
using static Classroom.Desktop.DesktopTheme;
using Panel = Avalonia.Controls.Panel;
using TextBox = Avalonia.Controls.TextBox;

namespace Classroom.Student;

internal sealed class StudentEntryWindow : Window
{
    private readonly DesktopTheme theme;
    private readonly string station;
    private readonly Func<string, CancellationToken, Task<string?>> signIn;
    private readonly Func<CancellationToken, Task<bool>> enterAsGuest;
    private readonly TextBox number;
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly List<Window> covers = [];
    private PixelRect[] covered = [];
    private Key? guestKeyDown;
    private CancellationTokenSource? loginAttempt;
    private bool interacting => loginAttempt is not null;
    private CancellationTokenSource? guestAttempt;
    private bool RequestingGuest => guestAttempt is not null;
    private volatile string guestPhase = "";
    private bool ending;

    private readonly Action? toggleTheme;
    private IBrush LoginBackdrop => theme.Dark ? Paint(theme.Canvas) : Avalonia.Media.Brushes.White;

    public StudentEntryWindow(DesktopTheme theme, string station, Func<string, CancellationToken, Task<string?>> signIn, Func<CancellationToken, Task<bool>> enterAsGuest,
        Action? toggleTheme = null)
    {
        this.theme = theme;
        this.station = station;
        this.signIn = signIn;
        this.enterAsGuest = enterAsGuest;
        this.toggleTheme = toggleTheme;
        Title = ProductIdentity.WindowTitle("เข้าสู่ระบบผู้ใช้", typeof(StudentEntryWindow).Assembly);
        CanResize = false;
        Topmost = true;
        ShowInTaskbar = false;
        SystemDecorations = SystemDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.None];
        ClosingBehavior = WindowClosingBehavior.OwnerWindowOnly;
        number = theme.Input("เลขประจำตัว", "กรอกเลขประจำตัว");
        number.MaxLength = 20;
        // F10 belongs to this window only. Consume it before the text box or
        // Windows menu handling, and keep the focused window alive until key-up.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (guestKeyDown == e.Key) { e.Handled = true; return; }
            if (guestKeyDown is not null || RequestingGuest) return;
            // Some shared Windows terminals reserve Ctrl+Alt combinations.
            if (!(e.Key == Key.F10 && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Alt)) &&
                !(e.Key == Key.G && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))) return;
            e.Handled = true;
            guestKeyDown = e.Key;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, e) =>
        {
            if (e.Key != guestKeyDown) return;
            e.Handled = true;
            guestKeyDown = null;
            QueueGuest();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) => guestKeyDown = null;
        Closing += (_, args) => args.Cancel = !ending && args.CloseReason == WindowCloseReason.WindowClosing;
        Opened += (_, _) => number.Focus();
        Closed += (_, _) =>
        {
            ending = true;
            guestPhase = "";
            loginAttempt?.Cancel();
            guestAttempt?.Cancel();
        };
        RefreshTheme();
    }

    public void RefreshTheme()
    {
        theme.Apply(this);
        Background = LoginBackdrop;
        foreach (var cover in covers) cover.Background = Background;
        if (number.Parent is Panel oldField) oldField.Children.Remove(number);
        if (feedback.Parent is Panel oldFeedback) oldFeedback.Children.Remove(feedback);
        feedback.Foreground = Paint(theme.Warn);
        theme.InputIcon(number, "card-2");
        var enter = theme.Action("เริ่มใช้งาน", "login-2", true);
        enter.IsDefault = true;
        enter.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        enter.HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        enter.Click += async (_, _) =>
        {
            if (ending || interacting || RequestingGuest) return;
            using var attempt = loginAttempt = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            WindowFeedback.Clear(this);
            number.IsEnabled = enter.IsEnabled = false;
            feedback.Text = "กำลังตรวจเลขประจำตัว";
            feedback.IsVisible = true;
            try
            {
                var problem = await signIn(number.Text?.Trim() ?? "", attempt.Token);
                if (!ending && !RequestingGuest && problem is not null) ShowFeedback(problem);
            }
            catch (OperationCanceledException)
            {
                if (!ending && !RequestingGuest) ShowFeedback("ตรวจเลขประจำตัวนานเกินไป กรุณาลองอีกครั้ง");
            }
            finally
            {
                loginAttempt = null;
                if (!ending)
                {
                    number.IsEnabled = enter.IsEnabled = true;
                    if (!RequestingGuest) { feedback.IsVisible = false; number.Focus(); }
                }
            }
        };
        var form = Column(13, theme.Text("เข้าสู่ระบบผู้ใช้", 29, bold: true),
            Column(5, theme.Text("เลขประจำตัว", 13, bold: true), number), enter, feedback,
            theme.Text("ลืมเลขประจำตัว กรุณาติดต่อผู้ดูแลห้อง", 13, theme.Muted));
        var scene = theme.SignIn(form, true, $"เครื่อง {station.ToUpperInvariant()}", theme.ThemeSwitch(() =>
        {
            if (interacting || RequestingGuest) return;
            if (toggleTheme is not null) toggleTheme();
            else { theme.Dark = !theme.Dark; RefreshTheme(); }
        }));
        scene.Background = Background;
        Content = scene;
    }

    public void ShowFeedback(string text)
    {
        feedback.IsVisible = false;
        WindowFeedback.Show(this, text);
    }

    private void QueueGuest()
    {
        if (ending || !IsVisible || RequestingGuest) return;
        guestPhase = "ui_dispatch";
        var attempt = guestAttempt = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        if (StudentApp.RuntimeLogged)
            attempt.Token.Register(() =>
            {
                var phase = guestPhase;
                if (phase.Length > 0) _ = Task.Run(() => Program.Journal.Write("guest_entry_timeout", reason: phase));
            });
        Dispatcher.UIThread.Post(() => _ = RequestGuest(attempt), DispatcherPriority.Background);
    }

    private async Task RequestGuest(CancellationTokenSource attempt)
    {
        var accepted = false;
        try
        {
            if (ending) return;
            attempt.Token.ThrowIfCancellationRequested();
            guestPhase = "agent_queue";
            accepted = await enterAsGuest(attempt.Token);
            if (!accepted && !ending) ShowFeedback("ยังเข้าใช้งานไม่ได้ ลองกด Ctrl+Alt+F10 อีกครั้งเมื่อเครื่องพร้อม");
        }
        catch (OperationCanceledException)
        {
            if (ending) return;
            ShowFeedback("เครื่องตอบสนองช้า กรุณากด Ctrl+Alt+F10 อีกครั้ง");
        }
        finally
        {
            guestAttempt = null;
            attempt.Dispose();
            if (!ending && !accepted)
            {
                feedback.IsVisible = interacting;
                if (interacting) feedback.Text = "กำลังตรวจเลขประจำตัว";
                else number.Focus();
            }
        }
    }

    public void BringForward(bool activate)
    {
        if (ending) return;
        var primary = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (primary is null) return;
        var otherScreens = Screens.All.Where(screen => screen.Bounds != primary.Bounds).Select(screen => screen.Bounds).ToArray();
        if (!covered.SequenceEqual(otherScreens))
        {
            ClearCovers();
            covered = otherScreens;
            foreach (var area in otherScreens)
            {
                var cover = new Window { ShowInTaskbar = false,
                    Topmost = true, ShowActivated = false, CanResize = false,
                    SystemDecorations = SystemDecorations.None, Background = Background,
                    Position = area.Position, WindowState = WindowState.FullScreen };
                covers.Add(cover);
                cover.Show();
            }
        }
        if (!IsVisible)
        {
            Position = primary.Bounds.Position;
            WindowState = WindowState.FullScreen;
            Show();
            activate = true;
        }
        if (WindowState != WindowState.FullScreen) WindowState = WindowState.FullScreen;
        if (activate && !interacting && !IsActive)
        {
            Activate();
            number.Focus();
        }
    }

    public void Dismiss()
    {
        if (ending) return;
        ending = true;
        guestPhase = "";
        loginAttempt?.Cancel();
        guestAttempt?.Cancel();
        Hide();
        ClearCovers();
        Close();
    }

    private void ClearCovers()
    {
        foreach (var cover in covers) cover.Close();
        covers.Clear();
    }
}
