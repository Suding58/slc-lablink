using System.Net.Sockets;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Classroom.Client;

namespace ClassroomSetupPreview;

internal sealed partial class SetupWindow
{
    private Control FindTeacherRoom(TextBox roomName)
    {
        var rooms = new ComboBox
        {
            PlaceholderText = "เลือกห้องที่พบ", IsVisible = false,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(rooms, "ห้องที่ค้นพบ");
        var status = Label("", 13, Muted);
        status.IsVisible = false;
        CancellationTokenSource? search = null;
        var scan = MakeButton("ค้นหาห้องใน LAN", "refresh", () => { });
        scan.Click += async (_, _) => await Scan();

        async Task Scan()
        {
            if (search is not null || preparingStudentProfile || !roomName.IsEffectivelyVisible) return;
            using var operation = new CancellationTokenSource();
            search = operation;
            var stop = operation.Token;
            scan.IsEnabled = false;
            status.IsVisible = true;
            status.Text = "กำลังค้นหาเครื่องผู้ดูแล…";
            try
            {
                var found = await Task.Run(async () =>
                {
                    using var firewall = DiscoveryFirewall.TryOpenInstaller();
                    return await LanDiscovery.Find(stop, receiveRoomOffers: true);
                }, stop);
                if (stop.IsCancellationRequested || !OnStudentSettings) return;
                rooms.ItemsSource = found.Select(room => room.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                rooms.IsVisible = found.Length > 0;
                status.IsVisible = found.Length == 0;
                status.Text = "ยังไม่พบห้องใน LAN · กรอกชื่อห้องเพื่อจับคู่ภายหลังได้";
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (SocketException) { status.Text = "ค้นหาผ่าน LAN ไม่สำเร็จ · กรอกชื่อห้องเพื่อจับคู่ภายหลังได้"; }
            finally
            {
                search = null;
                scan.IsEnabled = true;
            }
        }

        rooms.SelectionChanged += (_, _) =>
        {
            if (roomName.IsEffectivelyVisible && rooms.SelectedItem is string choice) roomName.Text = choice;
        };
        rooms.Unloaded += (_, _) => search?.Cancel();
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        Put(row, scan, 0, 0);
        Put(row, rooms, 1, 0);
        return Column(5, row, status);
    }
}
