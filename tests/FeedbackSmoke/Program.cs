using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Headless;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Classroom.Desktop;

AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
Application.Current!.Styles.Add(new FluentTheme());
var window = new Window { Width = 386, Height = 490, Content = new TextBox() };
window.Show();

void Pump(int milliseconds)
{
    using var timer = new CancellationTokenSource(milliseconds);
    Dispatcher.UIThread.MainLoop(timer.Token);
    window.UpdateLayout();
}

NotificationCard[] VisibleCards() => window.GetVisualDescendants().OfType<NotificationCard>()
    .Where(card => card.Bounds.Height > 1).ToArray();

void CheckActive(string expected)
{
    var card = VisibleCards().Single();
    var origin = card.TranslatePoint(new Point(), window)!.Value;
    if (origin.Y is < 0 or > 45 || origin.X < 0 || Math.Abs(origin.X + card.Bounds.Width / 2 - window.Bounds.Width / 2) > 3)
        throw new Exception("Notification is not at top center");
    if (!card.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == expected))
        throw new Exception("Wrong notification text");
}

Pump(150);
const string login = "ชื่อบัญชีหรือรหัสผ่านไม่ถูกต้อง";
const string settings = "รหัสตั้งค่าไม่ถูกต้อง";
WindowFeedback.Show(window, login);
Pump(900);
CheckActive(login);
WindowFeedback.Show(window, settings);
Pump(1100);
CheckActive(settings);
Pump(3500);
CheckActive(settings);
Pump(1500);
if (VisibleCards().Length != 0) throw new Exception("Notification still visible");
window.Close();
Console.WriteLine("PASS first warning, top center, replacement and automatic dismissal after 5s");
