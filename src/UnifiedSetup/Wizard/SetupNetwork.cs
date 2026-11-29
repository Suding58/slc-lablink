using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace ClassroomSetupPreview;

internal sealed partial class SetupWindow
{
    private DetectedAdapter[] teacherNetworks = [];
    private int selectedNetwork;
    private Task<DetectedAdapter[]>? adapterScan;
    private bool scanningAdapters;
    private string? adapterError;
    private bool NetworkAvailable => !scanningAdapters && adapterError is null && teacherNetworks.Length > 0;
    private DetectedAdapter TeacherNetwork => teacherNetworks[selectedNetwork];
    private string TeacherAddress => TeacherNetwork.Address;

    private Control NetworkPage()
    {
        if (scanningAdapters)
            return Section("กำลังค้นหาอะแดปเตอร์เครือข่าย", new ProgressBar { IsIndeterminate = true });
        if (adapterError is not null)
            return Callout("info-circle", "อ่านอะแดปเตอร์เครือข่ายไม่ได้", adapterError,
                MakeButton("ตรวจอีกครั้ง", "refresh", DiscoverAdapters));
        if (teacherNetworks.Length == 0)
            return Callout("info-circle", "ยังไม่พบเครือข่าย LAN", "ต่อสาย LAN หรือเชื่อมต่อ Wi-Fi แล้วกดตรวจอีกครั้ง",
                MakeButton("ตรวจอีกครั้ง", "refresh", DiscoverAdapters));
        var adapter = new ComboBox
        {
            ItemsSource = teacherNetworks.Select(network => network.Name).ToArray(),
            SelectedIndex = selectedNetwork,
            FontFamily = Niramit,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 42
        };
        AutomationProperties.SetName(adapter, "อะแดปเตอร์ LAN");
        adapter.SelectionChanged += (_, _) =>
        {
            if (adapter.SelectedIndex < 0 || adapter.SelectedIndex == selectedNetwork) return;
            selectedNetwork = adapter.SelectedIndex;
            ClearStatus();
            RenderPage();
        };
        var refresh = MakeButton("ตรวจอีกครั้ง", "refresh", DiscoverAdapters);
        var adapterField = Split(Column(4, Label("อะแดปเตอร์ LAN", 15, Ink, FontWeight.Medium), adapter), refresh);
        refresh.VerticalAlignment = VerticalAlignment.Bottom;
        var endpoint = Label(TeacherAddress.Length > 0 ? ExampleAddress : "รอ IPv4 จากเครือข่าย",
            16, Accent, FontWeight.SemiBold);
        return Column(12, Section("เครือข่ายเครื่องผู้ดูแล", adapterField),
            Callout("global", "ที่อยู่ปัจจุบันของเครื่องผู้ดูแล",
                "เครื่องผู้ใช้ค้นหาห้องใน LAN เดียวกันได้อัตโนมัติ", endpoint));
    }

    private string? ValidateNetwork()
    {
        if (!NetworkAvailable) return "รอการตรวจอะแดปเตอร์ LAN ก่อนติดตั้ง";
        return TeacherAddress.Length > 0 ? null : "เลือกอะแดปเตอร์ที่ได้รับ IPv4 แล้ว หรือกดตรวจอีกครั้ง";
    }

    private string? TeacherEndpointConflict()
    {
        if (resetTeacherRoom || Installer.ReadTeacherAddress() is not { } oldAddress) return null;
        var oldPort = new Uri(oldAddress).Port;
        return oldPort == new Uri(ExampleAddress).Port ? null : new TeacherAddressChanged(oldPort).Message;
    }

    private async void DiscoverAdapters()
    {
        if (scanningAdapters)
        {
            RenderPage();
            return;
        }

        scanningAdapters = true;
        adapterError = null;
        RenderPage();
        if (adapterScan is null || adapterScan.IsCompleted)
            adapterScan = Task.Run(Installer.Adapters);
        try
        {
            var previousIndex = teacherNetworks.Length == 0 ? -1 : TeacherNetwork.Index;
            teacherNetworks = await adapterScan.WaitAsync(TimeSpan.FromSeconds(10));
            selectedNetwork = Array.FindIndex(teacherNetworks, item => item.Index == previousIndex);
            if (selectedNetwork < 0)
                selectedNetwork = Array.FindIndex(teacherNetworks, item => item.Address.Length > 0 && item.HasGateway);
            if (selectedNetwork < 0)
                selectedNetwork = Math.Max(0, Array.FindIndex(teacherNetworks, item => item.Address.Length > 0));
        }
        catch (TimeoutException)
        {
            adapterError = "Windows ใช้เวลาอ่านอะแดปเตอร์นานกว่าปกติ กดย้อนกลับหรือกดตรวจอีกครั้งได้";
        }
        catch (Exception error)
        {
            adapterError = error.Message;
        }
        finally
        {
            scanningAdapters = false;
            if (step == Step.Network) RenderPage();
        }
    }

    private NetworkChoice SelectedNetwork() =>
        new(TeacherNetwork.Index, TeacherAddress, room.Trim(), int.Parse(port, CultureInfo.InvariantCulture));
}
