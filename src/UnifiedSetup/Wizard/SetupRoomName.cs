using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Classroom.Client;

namespace ClassroomSetupPreview;

internal sealed partial class SetupWindow
{
    private async Task PairBeforeInstall()
    {
        if (preparingStudentProfile) return;
        if (ValidateStudentSettings() is { } error)
        {
            Status(error, true);
            return;
        }
        if (LanDiscovery.PairingRoomName(studentRoomName) is not { } roomName)
        {
            Status("กรอกชื่อห้องเรียนให้ตรงกับเครื่องผู้ดูแล", true);
            return;
        }

        preparingStudentProfile = true;
        try
        {
            var code = Label("", 33, Accent, FontWeight.SemiBold);
            code.IsVisible = false;
            var status = Label("กำลังค้นหาเครื่องผู้ดูแลใน LAN…", 15, Muted);
            var cancel = MakeButton("กลับไปติดตั้งก่อน", "alt-arrow-left", () => { });
            var connect = MakeButton("เชื่อมต่อห้องนี้", "link", () => { }, primary: true);
            connect.IsVisible = false;
            var body = Column(12, Label("จับคู่ด้วยชื่อห้อง", 25, Ink, FontWeight.SemiBold), Label(roomName, 17, Ink),
                Label($"เครื่องนี้ {StudentDisplayName ?? Environment.MachineName}", 14, Muted), code, status, Row(8, cancel, connect));
            body.Margin = new Thickness(24);
            RenderOptions.SetTextRenderingMode(body, TextRenderingMode.Antialias);
            var dialog = new Window
            {
                Title = "SLC LabLink | จับคู่ด้วยชื่อห้อง", Width = 515, SizeToContent = SizeToContent.Height,
                CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Icon = Icon,
                RequestedThemeVariant = RequestedThemeVariant, Background = Paint(Surface), Content = body
            };
            using var waiting = new CancellationTokenSource();
            TaskCompletionSource? confirmed = null;
            cancel.Click += (_, _) => dialog.Close(null);
            connect.Click += (_, _) => confirmed?.TrySetResult();
            dialog.Closed += (_, _) => waiting.Cancel();
            void Display(RoomPairingView view)
            {
                code.Text = view.Comparison;
                code.IsVisible = view.Comparison is not null;
                status.Text = view.Message;
            }
            async Task Confirm(RoomPairingView view, CancellationToken stop)
            {
                Display(view);
                confirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                connect.IsVisible = true;
                try { await confirmed.Task.WaitAsync(stop); }
                finally { confirmed = null; connect.IsVisible = false; }
            }
            dialog.Opened += async (_, _) =>
            {
                using var firewall = DiscoveryFirewall.TryOpenInstaller();
                try
                {
                    var result = await RoomPairingFlow.Run(DeferredStationPairing.Create(roomName), PreviousPairedStudent,
                        Display, Confirm, waiting.Token, stationName: StudentDisplayName);
                    if (result is not null && !waiting.IsCancellationRequested) dialog.Close(result);
                }
                catch (OperationCanceledException) when (waiting.IsCancellationRequested) { }
            };
            var paired = await dialog.ShowDialog<RoomPairingResult?>(this);
            if (paired is null || !OnStudentSettings) return;
            ApplyStudentProfile(paired.Profile, paired.Reused);
        }
        finally { preparingStudentProfile = false; }
    }
}
