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
using Forms = System.Windows.Forms;

namespace Classroom.Student;

internal sealed class StudentEntryWindow : Window
{
    private readonly DesktopTheme theme;
    private readonly string station;
    private readonly Func<string, Task<string?>> signIn;
    private readonly Func<Task<bool>> enterAsGuest;
    private readonly TextBox number;
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly List<Window> covers = [];
    private PixelRect[] covered = [];
    private StationHotkey? guestHotkey;
    private bool interacting;
    private bool requestingGuest;
    private bool ending;

    private readonly Action? toggleTheme;
    private IBrush LoginBackdrop => theme.Dark ? Paint(theme.Canvas) : Avalonia.Media.Brushes.White;

    public StudentEntryWindow(DesktopTheme theme, string station, Func<string, Task<string?>> signIn, Func<Task<bool>> enterAsGuest,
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
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.F10 || e.KeyModifiers != (KeyModifiers.Control | KeyModifiers.Alt)) return;
            e.Handled = true;
            if (guestHotkey?.Registered != true) _ = RequestGuest();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        Closing += (_, args) => args.Cancel = !ending && args.CloseReason == WindowCloseReason.WindowClosing;
        Opened += (_, _) =>
        {
            guestHotkey = new StationHotkey(Forms.Keys.F10, () => Dispatcher.UIThread.Post(async () => await RequestGuest()));
            number.Focus();
        };
        Closed += (_, _) => guestHotkey?.Dispose();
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
            if (interacting || requestingGuest) return;
            interacting = true;
            WindowFeedback.Clear(this);
            number.IsEnabled = enter.IsEnabled = false;
            feedback.Text = "กำลังตรวจเลขประจำตัว";
            feedback.IsVisible = true;
            try
            {
                var problem = await signIn(number.Text?.Trim() ?? "");
                if (!ending && !requestingGuest && problem is not null) ShowFeedback(problem);
            }
            finally
            {
                interacting = false;
                if (!ending) { feedback.IsVisible = false; number.IsEnabled = enter.IsEnabled = true; number.Focus(); }
            }
        };
        var form = Column(13, theme.Text("เข้าสู่ระบบผู้ใช้", 29, bold: true),
            Column(5, theme.Text("เลขประจำตัว", 13, bold: true), number), enter, feedback,
            theme.Text("ลืมเลขประจำตัว กรุณาติดต่อผู้ดูแลห้อง", 13, theme.Muted));
        var scene = theme.SignIn(form, true, $"เครื่อง {station.ToUpperInvariant()}", theme.ThemeSwitch(() =>
        {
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

    private async Task RequestGuest()
    {
        if (ending || !IsVisible || requestingGuest) return;
        requestingGuest = true;
        WindowFeedback.Clear(this);
        feedback.Text = "กำลังเปิดให้เข้าใช้งานโดยไม่ระบุเลขประจำตัว";
        feedback.IsVisible = true;
        try
        {
            if (!await enterAsGuest() && !ending)
                ShowFeedback("ยังเข้าใช้งานไม่ได้ ลองกด Ctrl+Alt+F10 อีกครั้งเมื่อเครื่องพร้อม");
        }
        finally { requestingGuest = false; feedback.IsVisible = false; }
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
        ClearCovers();
        Close();
    }

    private void ClearCovers()
    {
        foreach (var cover in covers) cover.Close();
        covers.Clear();
    }
}
