using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Classroom.Client;

namespace Classroom.Desktop;

public static class WindowFeedback
{
    private static readonly ConditionalWeakTable<TopLevel, WindowNotificationManager> Managers = new();

    public static void Show(Control source, string message, bool warning = true)
    {
        if (string.IsNullOrWhiteSpace(message) || TopLevel.GetTopLevel(source) is not { } window) return;
        var manager = Managers.GetValue(window, static owner => new WindowNotificationManager(owner)
        {
            Position = NotificationPosition.TopCenter,
            MaxItems = 1
        });
        // A manager created on first use has not reached its first layout pass yet.
        manager.ApplyTemplate();
        manager.CloseAll();
        manager.Show(new Notification(warning ? "แจ้งเตือน" : ProductIdentity.Name, message,
            warning ? NotificationType.Warning : NotificationType.Information, TimeSpan.FromSeconds(5)));
    }

    public static void Clear(Control source)
    {
        if (TopLevel.GetTopLevel(source) is { } window && Managers.TryGetValue(window, out var manager))
            manager.CloseAll();
    }
}
