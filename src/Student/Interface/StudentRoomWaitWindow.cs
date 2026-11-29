using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Classroom.Client;
using Classroom.Desktop;
using static Classroom.Desktop.DesktopTheme;
using Button = Avalonia.Controls.Button;

namespace Classroom.Student;

internal sealed class StudentRoomWaitWindow : Window
{
    private readonly AgentConfig initial;
    private readonly DeferredStationPairing pending;
    private readonly Action<AgentConfig> connected;
    private readonly TextBlock message;
    private readonly TextBlock comparison;
    private readonly Button confirm;
    private readonly Button retry;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DesktopTheme theme = new();
    private StudentSettingsWindow? settings;
    private bool replacingRoom;
    private TaskCompletionSource? confirmation;
    private AgentConfig? approved;
    private bool working;
    private bool closing;

    public StudentRoomWaitWindow(AgentConfig initial, Action<AgentConfig> connected)
    {
        this.initial = initial;
        pending = initial.PendingPairing ?? throw new InvalidDataException("ไม่พบข้อมูลห้องที่รอจับคู่");
        this.connected = connected;
        theme.Apply(this);
        Title = ProductIdentity.WindowTitle("รอจับคู่", typeof(StudentRoomWaitWindow).Assembly);
        Width = 510;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        Icon = WindowIcon();
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        message = theme.Text("กำลังค้นหาเครื่องผู้ดูแลใน LAN…", 15, theme.Muted);
        comparison = theme.Text("", 30, theme.Accent, bold: true);
        comparison.IsVisible = false;
        confirm = theme.Action("เชื่อมต่อห้องนี้", "link", true);
        retry = theme.Action("ลองอีกครั้ง", "refresh");
        confirm.IsVisible = retry.IsVisible = false;
        var body = Column(12, Brand(onDark: false), theme.Text("รอจับคู่กับเครื่องผู้ดูแล", 26, bold: true),
            theme.Text(pending.RoomName, 18, bold: true), theme.Text($"เครื่องนี้ {initial.StationName ?? Environment.MachineName}", 13, theme.Muted),
            comparison, message, Row(8, confirm, retry));
        Content = new Border { Child = Box(theme.Surface, body, 16, new Thickness(20), theme.Line), Padding = new Thickness(20) };
        confirm.Click += (_, _) => confirmation?.TrySetResult();
        retry.Click += async (_, _) =>
        {
            if (approved is { } pairing) Save(pairing);
            else await Begin();
        };
        Opened += async (_, _) => await Begin();
        Closing += (_, args) =>
        {
            if (closing || args.CloseReason != WindowCloseReason.WindowClosing) return;
            args.Cancel = true;
            WindowState = WindowState.Minimized;
        };
        Closed += (_, _) => { closing = true; lifetime.Cancel(); lifetime.Dispose(); };
    }

    internal void ShowWaiting()
    {
        if (closing) return;
        if (settings is not null) { settings.Activate(); return; }
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    internal async void ShowSettings()
    {
        if (closing) return;
        if (settings is not null) { settings.Activate(); return; }
        ShowWaiting();
        var dialog = new StudentSettingsWindow(theme, initial, pending.RoomName, updated =>
        {
            if (closing) return Task.FromResult<string?>("เครื่องกำลังสลับการเชื่อมต่อ");
            var error = updated == initial ? null : StudentConfiguration.Save(StudentApp.ConfigurationPath, updated, initial);
            if (error is null && updated != initial)
            {
                replacingRoom = pending != updated.PendingPairing;
                closing = true;
                Dispatcher.UIThread.Post(() => { Close(); connected(updated); }, DispatcherPriority.Background);
            }
            return Task.FromResult(error);
        });
        settings = dialog;
        try { await dialog.ShowDialog(this); }
        finally { settings = null; }
    }

    internal void StopWaiting() { if (!closing) { closing = true; Close(); } }

    private void Display(RoomPairingView view)
    {
        if (closing) return;
        message.Text = view.Message;
        comparison.Text = view.Comparison;
        comparison.IsVisible = view.Comparison is not null;
    }

    private async Task Confirm(RoomPairingView view, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        Display(view);
        confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        confirm.IsVisible = true;
        try { await confirmation.Task.WaitAsync(stop); }
        finally { confirmation = null; confirm.IsVisible = false; }
    }

    private async Task Begin()
    {
        if (working || closing) return;
        var stop = lifetime.Token;
        working = true;
        retry.IsVisible = false;
        try
        {
            var result = await RoomPairingFlow.Run(pending, null, Display, Confirm, stop,
                retainRequestOnShutdown: () => !replacingRoom, stationName: initial.StationName);
            if (result is not null && !closing) Save(result.Profile);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            working = false;
            if (!closing) retry.IsVisible = true;
        }
    }

    private void Save(AgentConfig profile)
    {
        approved = profile;
        var paired = initial with { Origin = profile.Origin, DeviceId = profile.DeviceId, DeviceKey = profile.DeviceKey,
            CertificateSha256 = profile.CertificateSha256, PendingPairing = null, RoomName = profile.RoomName ?? pending.RoomName };
        if (StudentConfiguration.Save(StudentApp.ConfigurationPath, paired, initial) is { } error)
        {
            retry.Content = "บันทึกอีกครั้ง";
            Display(new(error));
            retry.IsVisible = true;
            return;
        }
        closing = true;
        connected(paired);
        Close();
    }
}
