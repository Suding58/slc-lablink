using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Media;
using HorizontalAlignment = Avalonia.Layout.HorizontalAlignment;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Classroom.Desktop;
using Classroom.Client;

namespace Classroom.Teacher;

public partial class ManagementWindow : UserControl, IDisposable
{
    private sealed record DeskChoice(string Id, string Name, string? Address, bool Online, string Status, string Version);
    private sealed record Choice<T>(T Value, string Label);
    private sealed record InventoryChoice(Desk Desk, StationInventory? Inventory);
    private sealed record ResultRow(string Time, string Device, string Action, string Status, string Detail,
        bool Success, bool Warning);
    private readonly ClassroomApi api;
    private readonly Func<Desk, Task> renameStation;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer resultsTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly StationAudioPlayback audio;
    private ActionResult[] recent = [];
    private bool refreshing;

    internal ManagementWindow(ClassroomApi api, Desk[] desks, string? initial, Func<Desk, Task> renameStation, StationAudioPlayback audio)
    {
        this.api = api;
        this.renameStation = renameStation;
        this.audio = audio;
        InitializeComponent();
        Targets.ItemTemplate = new FuncDataTemplate<DeskChoice>((choice, _) =>
        {
            if (choice is null) return null;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 7 };
            DesktopTheme.Put(row, DesktopTheme.DeviceMark(choice.Online), 0);
            var text = DesktopTheme.Column(2,
                new TextBlock { Text = choice.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = $"{choice.Status} · {choice.Version}",
                    FontSize = 12, Opacity = .8, TextTrimming = TextTrimming.CharacterEllipsis });
            ToolTip.SetTip(text, string.Join(" · ", new[] { choice.Name, choice.Address, choice.Version }.Where(value => value is not null)));
            DesktopTheme.Put(row, text, 1);
            var mark = new Border { Child = new Viewbox { Width = 11, Height = 11, Child = new SolarGlyph { Glyph = "check" } } };
            mark.Classes.Add("target-check");
            DesktopTheme.Put(row, mark, 2);
            return row;
        });
        PowerDelay.ItemsSource = new[] { "30 วินาที", "1 นาที", "2 นาที", "5 นาที" };
        PowerDelay.SelectedIndex = 0;
        PowerCards.SizeChanged += (_, args) =>
        {
            bool stacked = args.NewSize.Width < 500;
            if (Grid.GetRow(PowerCard) == (stacked ? 1 : 0)) return;
            PowerCards.ColumnDefinitions = new ColumnDefinitions(stacked ? "*" : "*,*");
            PowerCards.RowDefinitions = new RowDefinitions(stacked ? "Auto,Auto" : "Auto");
            Grid.SetColumn(PowerCard, stacked ? 0 : 1);
            Grid.SetRow(PowerCard, stacked ? 1 : 0);
        };
        InitializeAccess();
        LoadQuickLaunch();
        UpdateDesks(desks, initial is null ? [] : [initial]);
        resultsTimer.Tick += async (_, _) => await Task.WhenAll(ReadResults(), RefreshPolicyResults(), ReadPower());
        audio.Changed += OnAudioChanged;
        LatestResultsOnly.IsCheckedChanged += (_, _) => ShowResults();
    }

    private Desk[] currentDesks = [];
    private bool active;
    private bool disposed;
    private bool updatingDesks;
    private Window OwnerWindow => (Window)TopLevel.GetTopLevel(this)!;

    internal void UpdateDesks(Desk[] desks, string[]? selection = null)
    {
        if (Targets.ItemsSource is not null && currentDesks.SequenceEqual(desks)) return;
        selection ??= Selected().Select(desk => desk.Id).ToArray();
        currentDesks = desks;
        var rows = desks.OrderBy(desk => desk.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(desk => desk.Id)
            .Select(desk => new DeskChoice(desk.Id, desk.Name, desk.Address, desk.Online,
            desk.ServiceIssue is not null ? $"รอซ่อม · {desk.ServiceIssue}" : !desk.Online ? "ออฟไลน์" : desk.Entry == EntryState.Waiting ? "รอใส่รหัส" :
                desk.Entry == EntryState.Guest ? "เข้าแบบไม่ระบุเลข" : desk.Management ? "ออนไลน์" : "รออัปเดต",
            desk.Version is { } version ? $"v{version.Display}" : "ไม่ทราบเวอร์ชัน")).ToArray();
        if (Targets.ItemsSource is not DeskChoice[] current || !current.SequenceEqual(rows))
        {
            updatingDesks = true;
            try
            {
                Targets.UnselectAll();
                Targets.ItemsSource = rows;
                Targets.UnselectAll();
                for (var index = 0; index < rows.Length; index++)
                    if (selection.Contains(rows[index].Id)) Targets.Selection.Select(index);
            }
            finally { updatingDesks = false; }
        }
        SelectAllTargets.IsEnabled = rows.Length > 0;
        UpdateTargetSummary();
        if (recent.Any(item => item.Status is "queued" or "sent")) ShowResults();
        if (active && selection.Any(id => !desks.Any(desk => desk.Id == id)))
            _ = Task.WhenAll(LoadPolicy(), RefreshPolicyResults());
    }

    internal void SelectDesk(string id)
    {
        if (Targets.ItemsSource?.OfType<DeskChoice>().FirstOrDefault(choice => choice.Id == id) is not { } row) return;
        updatingDesks = true;
        try
        {
            Targets.SelectedItems!.Clear();
            Targets.SelectedItems.Add(row);
        }
        finally { updatingDesks = false; }
        UpdateTargetSummary();
        if (active) _ = Task.WhenAll(LoadPolicy(), RefreshPolicyResults());
        Targets.ScrollIntoView(row);
    }

    internal void Resume()
    {
        if (active || disposed) return;
        active = true;
        resultsTimer.Start();
        _ = Task.WhenAll(LoadPolicy(), ReadResults(), RefreshPolicyResults());
    }

    internal void Pause()
    {
        active = false;
        policyRevision++;
        resultsTimer.Stop();
        audio.Stop(this);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Pause();
        audio.Changed -= OnAudioChanged;
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private Desk[] Selected()
    {
        var ids = Targets.SelectedItems!.OfType<DeskChoice>().Select(choice => choice.Id).ToHashSet(StringComparer.Ordinal);
        return currentDesks.Where(desk => ids.Contains(desk.Id)).ToArray();
    }

    private void OnSelectAll(object? sender, RoutedEventArgs e)
    {
        var eligible = currentDesks.Where(desk => desk.ServiceIssue is null).Select(desk => desk.Id).ToArray();
        SelectDevices(Selected().Select(desk => desk.Id).ToHashSet().SetEquals(eligible) ? [] : eligible);
    }

    internal void SelectDevices(string[] ids)
    {
        updatingDesks = true;
        try
        {
            Targets.UnselectAll();
            if (Targets.ItemsSource is DeskChoice[] rows)
                for (var i = 0; i < rows.Length; i++)
                    if (ids.Contains(rows[i].Id, StringComparer.Ordinal)) Targets.Selection.Select(i);
        }
        finally { updatingDesks = false; }
        UpdateTargetSummary();
        if (active) _ = Task.WhenAll(LoadPolicy(), RefreshPolicyResults(), ReadPower());
    }

    private async void OnTargetsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingDesks) return;
        UpdateTargetSummary();
        if (active) await Task.WhenAll(LoadPolicy(), RefreshPolicyResults());
    }

    private async void OnRenameStation(object sender, RoutedEventArgs args)
    {
        if (Selected() is [{ PairingId: not null } desk]) await renameStation(desk);
    }

    private void UpdateTargetSummary()
    {
        var selected = Selected();
        var count = selected.Length;
        TargetSummary.Text = currentDesks.Length == 0 ? "ยังไม่มีเครื่องที่จับคู่"
            : $"เลือก {count}/{currentDesks.Length} · ออนไลน์ {currentDesks.Count(desk => desk.Online)}";
        SelectAllLabel.Text = count > 0 && selected.Select(desk => desk.Id).ToHashSet()
            .SetEquals(currentDesks.Where(desk => desk.ServiceIssue is null).Select(desk => desk.Id))
            ? "ล้างการเลือก" : "เลือกเครื่องพร้อมใช้ทั้งหมด";
        AutomationProperties.SetName(SelectAllTargets, SelectAllLabel.Text);
        RenameStation.IsEnabled = selected is [{ PairingId: not null }];
        EditWakeMac.IsEnabled = selected is [{ PairingId: not null }];
        WakeMacStatus.Text = selected is [var desk]
            ? desk.WakeMac is { } mac ? $"Wake-on-LAN · {DisplayMac(mac)}" :
                desk.WakeSupported ? "พร้อมเปิดผ่าน VMware" : "ยังไม่ได้ตั้ง MAC สำหรับ Wake-on-LAN"
            : count > 1 ? $"พร้อมส่งคำสั่งเปิด {selected.Count(desk => desk.WakeSupported)}/{count} เครื่อง" : "";
        DeviceActions.IsEnabled = FileActions.IsEnabled = count > 0;
        UpdateAccessTargets(selected);
    }

    private async void OnPower(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<DeviceAction>(tag, out var kind)) return;
        var targets = Selected();
        if (targets.Length == 0) { WindowFeedback.Show(this, "เลือกเครื่องผู้ใช้ก่อน"); return; }
        if (kind == DeviceAction.Wake)
        {
            if (targets is [{ WakeSupported: false } missing]) await ConfigureWakeMac(missing);
            else await Send(kind, targets, null, null);
            return;
        }
        int[] times = [30, 60, 120, 300];
        var delay = times[Math.Max(0, PowerDelay.SelectedIndex)];
        if (!await Confirm($"เริ่มนับถอยหลัง {delay} วินาทีเพื่อ{Caption(tag)} {targets.Length} เครื่องหรือไม่", Caption(tag))) return;
        await SendPower(targets, kind, delay);
    }

    private async void OnCancelPower(object sender, RoutedEventArgs e)
    {
        var targets = Selected();
        if (targets.Length == 0) { WindowFeedback.Show(this, "เลือกเครื่องที่ต้องการยกเลิกก่อน"); return; }
        await SendPower(targets, null, 0);
    }

    private async void OnWakeMac(object sender, RoutedEventArgs e)
    {
        if (Selected() is [var desk]) await ConfigureWakeMac(desk);
    }

    private static string DisplayMac(string mac) => string.Join(":", Convert.FromHexString(mac).Select(value => value.ToString("X2")));

    private async Task ConfigureWakeMac(Desk desk)
    {
        if (desk.PairingId is not { } pairing) return;
        var theme = new DesktopTheme { Dark = OwnerWindow.RequestedThemeVariant == Avalonia.Styling.ThemeVariant.Dark };
        var input = theme.Input("MAC ของอะแดปเตอร์ LAN", "เช่น 00:11:22:33:44:55");
        input.MaxLength = 32;
        input.Text = desk.WakeMac is { } configured ? DisplayMac(configured) : "";
        var detected = theme.Action("ใช้ MAC ที่เครื่องรายงาน", "devices");
        detected.IsVisible = desk.DetectedWakeMac is not null;
        detected.Click += (_, _) => { if (desk.DetectedWakeMac is { } mac) input.Text = DisplayMac(mac); };
        var feedback = theme.Text("", 14, theme.Warn);
        var cancel = theme.Action("ยกเลิก", "close-circle");
        var save = theme.Action("บันทึก", "check-circle", true);
        save.IsDefault = true;
        var dialog = new Window
        {
            Title = $"Wake-on-LAN · {desk.Name}", Width = 470, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = DesktopTheme.Box(theme.Surface, DesktopTheme.Column(12,
                theme.Text($"Wake-on-LAN · {desk.Name}", 22, bold: true),
                theme.Text("ใช้ MAC ของพอร์ต Ethernet ที่ต่อกับห้องคอม เว้นว่างเพื่อล้างค่าที่ตั้งไว้ในโปรแกรม", 14),
                input, detected, feedback, DesktopTheme.Row(8, cancel, save)), padding: new Thickness(20))
        };
        theme.Apply(dialog);
        cancel.Click += (_, _) => dialog.Close(false);
        save.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(input.Text) && WakeOnLan.NormalizeMac(input.Text) is null)
            { feedback.Text = "กรอก MAC แบบ 6 คู่ เช่น 00:11:22:33:44:55"; return; }
            dialog.Close(true);
        };
        if (!await dialog.ShowDialog<bool>(OwnerWindow) || !active) return;
        try
        {
            await api.Post($"api/teacher/tools/wake-mac/{desk.Id}", new SetStationWakeMac(pairing, WakeOnLan.NormalizeMac(input.Text)), lifetime.Token);
            UpdateDesks(await api.Get<Desk[]>("api/teacher/desks", lifetime.Token));
            Feedback.Text = $"บันทึกค่า Wake-on-LAN ของ {desk.Name} แล้ว";
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        { if (active) WindowFeedback.Show(this, "บันทึก MAC ไม่สำเร็จ ตรวจการเชื่อมต่อและการจับคู่ของเครื่อง"); }
    }

    private async void OnForceCloseOpenApps(object sender, RoutedEventArgs e)
    {
        var targets = Selected();
        if (targets.Length == 0) { WindowFeedback.Show(this, "เลือกเครื่องผู้ใช้ก่อน"); return; }
        var message = $"บังคับปิดโปรแกรมที่ยังเปิดอยู่บน {targets.Length} เครื่องหรือไม่ งานที่ยังไม่ได้บันทึกอาจหาย";
        if (!await Confirm(message, "บังคับปิดโปรแกรม")) return;
        if (active) await Send(DeviceAction.ForceCloseOpenApps, targets, null, null);
    }

    private async void OnShowDesktop(object sender, RoutedEventArgs e)
    {
        var targets = Selected();
        if (targets.Length == 0) { WindowFeedback.Show(this, "เลือกเครื่องผู้ใช้ก่อน"); return; }
        await Send(DeviceAction.ShowDesktop, targets, null, null);
    }

    private async void OnUpdateProgram(object sender, RoutedEventArgs e)
    {
        var targets = Selected().OrderBy(desk => desk.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(desk => desk.Id).ToArray();
        if (targets.Length == 0) { WindowFeedback.Show(this, "เลือกเครื่องที่จะอัปเดตก่อน"); return; }
        LanRelease release;
        var updateButton = sender as Button;
        if (updateButton is not null) updateButton.IsEnabled = false;
        try
        {
            release = await api.Get<LanRelease>("api/teacher/tools/update-release", lifetime.Token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or
            System.Text.Json.JsonException)
        {
            if (active) WindowFeedback.Show(this, error is HttpRequestException { StatusCode: HttpStatusCode.NotFound }
                ? "ไม่พบชุดอัปเดต LAN · เปิดตัวติดตั้งบนเครื่องผู้ดูแลแล้วเผยแพร่ชุดอัปเดตจากไฟล์นี้"
                : "ตรวจชุดอัปเดต LAN ไม่สำเร็จ กรุณาลองอีกครั้ง");
            return;
        }
        finally { if (updateButton is not null) updateButton.IsEnabled = true; }
        if (!active) return;
        var administratorBuild = typeof(ManagementWindow).Assembly.GetName().Version!.ToString(3);
        if (!release.IsValid("student") || Version.Parse(release.Version) < Version.Parse(administratorBuild))
        {
            WindowFeedback.Show(this, $"ชุด LAN v{release.PublicVersion} บิลด์ {release.Version} เก่ากว่าเครื่องผู้ดูแล · เผยแพร่จากตัวติดตั้งรุ่นปัจจุบันก่อน");
            return;
        }

        const string title = "อัปเดตโปรแกรมผ่าน LAN";
        var theme = new DesktopTheme { Dark = OwnerWindow.RequestedThemeVariant == Avalonia.Styling.ThemeVariant.Dark };
        var sequential = new RadioButton { Content = "ทีละเครื่อง", GroupName = "UpdateMode", IsChecked = true };
        var parallel = new RadioButton { Content = "พร้อมกัน", GroupName = "UpdateMode" };
        var confirm = theme.Action("เริ่มอัปเดต", "check-circle", true);
        var cancel = theme.Action("ยกเลิก", "close-circle");
        var buttons = DesktopTheme.Row(8, cancel, confirm);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var dialog = new Window
        {
            Title = title, Width = 490, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = DesktopTheme.Box(theme.Surface, DesktopTheme.Column(12,
                theme.Text(title, 22, bold: true),
                theme.Text($"ชุดที่จะส่ง v{release.PublicVersion} · บิลด์ {release.Version}", 15, theme.Muted),
                theme.Text(release.FullStation ? "ครบชุด · โปรแกรม ตัวช่วยเริ่มระบบ และบริการ Windows" :
                    "ชุดเดิม · อัปเดตเฉพาะโปรแกรมผู้ใช้", 14, theme.Muted),
                theme.Text($"เลือก {targets.Length} เครื่อง โปรแกรมบนเครื่องผู้ใช้จะเปิดใหม่หลังติดตั้ง"),
                DesktopTheme.Column(3, sequential, theme.Text("รอผลของเครื่องก่อนหน้า แล้วส่งคิวตามลำดับรายชื่อ", 13, theme.Muted)),
                DesktopTheme.Column(3, parallel, theme.Text("ให้เครื่องในชุดนี้ดาวน์โหลดและติดตั้งในเวลาเดียวกัน", 13, theme.Muted)),
                buttons), padding: new Thickness(20))
        };
        theme.Apply(dialog);
        cancel.Click += (_, _) => dialog.Close(false);
        confirm.Click += (_, _) => dialog.Close(true);
        if (!await dialog.ShowDialog<bool>(OwnerWindow) || !active) return;
        var mode = parallel.IsChecked == true ? LanUpdateMode.Parallel : LanUpdateMode.Sequential;
        await Send(DeviceAction.UpdateProgram, targets, null, null, mode, release.Version);
    }

    private async Task SendPower(Desk[] targets, DeviceAction? action, int seconds)
    {
        try
        {
            var response = await api.Post<PowerOrder[]>("api/teacher/workflow/power",
                new PowerOrderRequest(targets.Select(desk => desk.Id).ToArray(), action, seconds), lifetime.Token);
            var count = response.Count(item => item.Status == (action is null ? "cancelled" : "scheduled"));
            RenderPower(response);
            var blocked = response.Count(item => item.Status is "shared-host" or "unverified-host");
            Feedback.Text = action is null ? $"ยกเลิกแล้ว {count} เครื่อง" :
                blocked == 0 ? $"กำลังนับถอยหลัง {count} เครื่อง" :
                count == 0 ? $"งดส่งคำสั่ง {blocked} เครื่อง · ดูเหตุผลรายเครื่อง" :
                $"กำลังนับถอยหลัง {count} เครื่อง · งดส่งคำสั่ง {blocked} เครื่อง";
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        { WindowFeedback.Show(this, "ส่งคำสั่งไม่ได้ ตรวจการเชื่อมต่อแล้วลองอีกครั้ง"); }
    }

    private bool readingPower;

    private async Task ReadPower()
    {
        if (!active || readingPower || ToolTabs.SelectedIndex != 1) return;
        readingPower = true;
        try { RenderPower(await api.Get<PowerOrder[]>("api/teacher/workflow/power", lifetime.Token)); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        { if (active) PowerCountdownStatus.Text = "อ่านสถานะนับถอยหลังไม่ได้"; }
        finally { readingPower = false; }
    }

    private void RenderPower(PowerOrder[] orders)
    {
        var selected = Selected().ToDictionary(desk => desk.Id, desk => desk.Name, StringComparer.Ordinal);
        PowerCountdownStatus.Text = string.Join(Environment.NewLine, orders
            .Where(item => selected.ContainsKey(item.Device)).Select(item => $"{selected[item.Device]} · " + (item.Status switch
            {
                "scheduled" => $"{Caption(item.Action.ToString())}ใน {item.SecondsLeft} วินาที",
                "cancelled" => "ยกเลิกแล้ว",
                "committed" => "เริ่มส่งคำสั่งให้ Windows แล้ว",
                "submitted" => "Windows รับคำสั่งแล้ว",
                "offline" => "เครื่องออฟไลน์",
                "unsupported" => "อัปเดตโปรแกรมผู้ใช้ก่อน",
                "shared-host" => "งดปิดหรือรีสตาร์ต · ใช้ Windows ร่วมกับเครื่องอื่น",
                "unverified-host" => "งดปิดหรือรีสตาร์ต · ยังยืนยันว่าเป็นเครื่องแยกไม่ได้",
                "expired" => "เครื่องไม่ได้รับคำสั่งทันเวลา",
                "unconfirmed" => "ยังไม่ได้รับผลยืนยันจาก Windows",
                "failed" => item.WindowsError switch
                {
                    5 or 1300 or 1314 => $"Windows ไม่ให้สิทธิ์ปิดหรือรีสตาร์ต (รหัส {item.WindowsError}) · ซ่อมแซมตัวติดตั้งผู้ใช้ด้วยสิทธิ์ผู้ดูแล",
                    1115 or 1190 => $"Windows กำลังปิดหรือรีสตาร์ตเครื่องอยู่แล้ว (รหัส {item.WindowsError})",
                    int code => $"Windows ปฏิเสธคำสั่ง (รหัส {code})",
                    _ => "เครื่องผู้ใช้รายงานว่าสั่งปิดหรือรีสตาร์ตไม่สำเร็จ"
                },
                _ => "ไม่ทราบสถานะคำสั่ง"
            })));
    }

    private async void OnStudentAccess(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<DeviceAction>(tag, out var kind)) return;
        var targets = Selected();
        if (targets.Length == 0) { WindowFeedback.Show(this, "เลือกเครื่องผู้ใช้ก่อน"); return; }
        var prompt = kind == DeviceAction.SignOut
            ? $"ให้ {targets.Length} เครื่องออกจากระบบ {ProductIdentity.Name} และกลับไปหน้าใส่เลขประจำตัวหรือไม่"
            : $"อนุญาตให้ {targets.Length} เครื่องเข้าใช้งานโดยไม่ระบุเลขประจำตัวหรือไม่";
        if (!await Confirm(prompt, Caption(tag))) return;
        await Send(kind, targets, null, null);
    }

    private async void OnWindowsSession(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<DeviceAction>(tag, out var kind) ||
            kind is not (DeviceAction.DisconnectWindowsSession or DeviceAction.LogOffWindowsSession)) return;
        var targets = Selected();
        if (targets.Length == 0) { WindowFeedback.Show(this, "เลือกเครื่องผู้ใช้ก่อน"); return; }
        var prompt = kind == DeviceAction.DisconnectWindowsSession
            ? $"ตัดการเชื่อมต่อเซสชัน Windows ของเครื่องที่เลือก {targets.Length} เครื่องหรือไม่ ผู้ใช้สามารถเชื่อมต่อกลับมายังเซสชันเดิมได้ตามนโยบาย Windows"
            : $"ออกจาก Windows ของเครื่องที่เลือก {targets.Length} เครื่องหรือไม่ โปรแกรมในเซสชันจะปิดและงานที่ยังไม่ได้บันทึกอาจสูญหาย";
        if (await Confirm(prompt, Caption(tag)) && active) await Send(kind, targets, null, null);
    }

    private async void OnMute(object sender, RoutedEventArgs e) =>
        await Send(DeviceAction.SetMute, Selected(), null, int.Parse((string)((Button)sender!).Tag!));
    private async void OnVolumeStep(object sender, RoutedEventArgs e) =>
        await Send(DeviceAction.AdjustVolume, Selected(), null, int.Parse((string)((Button)sender!).Tag!));
    private async void OnSetVolume(object sender, RoutedEventArgs e) =>
        await Send(DeviceAction.SetVolume, Selected(), null, (int)Volume.Value);


    private async Task<InventoryChoice[]> ReadInventories(Desk[] desks) => await Task.WhenAll(desks.Select(async desk =>
    {
        try
        {
            var inventory = await api.Get<StationInventory>($"api/teacher/tools/inventory/{Uri.EscapeDataString(desk.Id)}", lifetime.Token);
            return new InventoryChoice(desk, inventory);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or System.Text.Json.JsonException)
        {
            return new InventoryChoice(desk, null);
        }
    }));


    private async Task Send(DeviceAction kind, Desk[] targets, string? text, int? value, LanUpdateMode? updateMode = null,
        string? expectedUpdateBuild = null)
    {
        if (targets.Length == 0) { WindowFeedback.Show(this, "เลือกเครื่องผู้ใช้ก่อน"); return; }
        await Request(() => api.Post("api/teacher/tools/action",
            new ActionRequest(targets.Select(desk => desk.Id).ToArray(), kind, text, value,
                UpdateMode: updateMode, ExpectedUpdateBuild: expectedUpdateBuild), lifetime.Token),
            updateMode == LanUpdateMode.Sequential ? "เพิ่มคิวอัปเดตทีละเครื่องแล้ว ดูผลรายเครื่องในตาราง" :
                "ส่งคำสั่งแล้ว ดูผลรายเครื่องในตาราง",
            expectedUpdateBuild is null ? null : "ชุดอัปเดต LAN เปลี่ยนระหว่างยืนยัน กรุณาเปิดคำสั่งอัปเดตอีกครั้ง");
    }

    private async void OnSendFile(object sender, RoutedEventArgs e)
    {
        var targets = Selected();
        if (targets.Length == 0) { WindowFeedback.Show(this, "เลือกเครื่องผู้ใช้ก่อน"); return; }
        var picker = (await OwnerWindow.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "เลือกไฟล์ที่จะส่ง" })).FirstOrDefault();
        if (picker is null) return;
        var inventories = await ReadInventories(targets);
        if (!active || !targets.SequenceEqual(Selected())) return;
        var (confirmed, target) = await PickDestination(picker.Name, inventories);
        if (!confirmed) return;
        await UploadAsset("files", picker, targets, target, "ส่งไฟล์เข้าแถวแล้ว ดูผลรับไฟล์รายเครื่องในตาราง");
    }

    private async void OnSetWallpaper(object sender, RoutedEventArgs e)
    {
        var targets = Selected();
        if (targets.Length == 0) { WindowFeedback.Show(this, "เลือกเครื่องผู้ใช้ก่อน"); return; }
        var picker = (await OwnerWindow.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "เลือกรูปพื้นหลัง Desktop",
            FileTypeFilter = [new FilePickerFileType("JPG, PNG, BMP") { Patterns = ["*.jpg", "*.jpeg", "*.png", "*.bmp"] }]
        })).FirstOrDefault();
        if (picker is null) return;
        if (!ManagementLimits.ValidWallpaper(picker.Name))
        {
            WindowFeedback.Show(this, "เลือกไฟล์ JPG, PNG หรือ BMP");
            return;
        }
        await UploadAsset("wallpaper", picker, targets, null, "ส่งรูปพื้นหลังแล้ว ดูผลรายเครื่องในตาราง");
    }

    private async Task UploadAsset(string endpoint, IStorageFile picker, Desk[] targets, FileDestination? target, string feedback)
    {
        await Request(async () =>
        {
            await using var stream = await picker.OpenReadAsync();
            var isFile = endpoint == "files";
            if (!stream.CanSeek || !ManagementLimits.ValidFilename(picker.Name) || stream.Length < 1)
                throw new IOException("เลือกไฟล์ที่มีข้อมูล เปิดอ่านได้ และมีชื่อที่ Windows รองรับ");
            if (!isFile && stream.Length > ManagementLimits.MaxFileBytes)
                throw new IOException("รูปพื้นหลังต้องมีขนาดไม่เกิน 10 MiB");
            if (isFile && targets.All(desk => desk.Online && !desk.CanReceiveFile(stream.Length)))
                throw new IOException("อัปเดตโปรแกรมบนเครื่องผู้ใช้เพื่อรองรับไฟล์ขนาดนี้");
            var query = string.Join("&", targets.Select(desk => $"device={Uri.EscapeDataString(desk.Id)}"));
            if (target is not null)
                query += $"&folder={target.Root}&subfolder={Uri.EscapeDataString(target.Subfolder ?? "")}";
            await api.Upload<bool>($"api/teacher/tools/{endpoint}?name={Uri.EscapeDataString(picker.Name)}&{query}",
                stream, lifetime.Token, isFile ? ManagementLimits.TransferTimeout(stream.Length) : null);
        }, feedback);
    }

    private async Task<(bool Confirmed, FileDestination? Target)> PickDestination(string name, InventoryChoice[] inventories)
    {
        bool HasFolder(DeliveryRoot root) => inventories.All(row => row.Inventory?.Folders.Any(folder => folder.Root == root) == true);
        var labels = new Choice<DeliveryRoot>[]
        {
            new(DeliveryRoot.Inbox, "ไฟล์จากผู้ดูแล"), new(DeliveryRoot.Desktop, "Desktop"),
            new(DeliveryRoot.Documents, "Documents"), new(DeliveryRoot.Downloads, "Downloads")
        };
        var locations = new ComboBox
        {
            ItemsSource = labels.Where(item => item.Value == DeliveryRoot.Inbox || HasFolder(item.Value)).ToArray(),
            DisplayMemberBinding = new Binding(nameof(Choice<DeliveryRoot>.Label)),
            SelectedIndex = 0, Margin = new Thickness(0, 5, 0, 10)
        };
        var sub = new TextBox { Margin = new Thickness(0, 5, 0, 8), MaxLength = 200, Padding = new Thickness(4) };
        AutomationProperties.SetName(sub, "โฟลเดอร์ย่อย");
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
        var confirm = new Button { Content = "ส่งไฟล์", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right };
        var body = new StackPanel { Margin = new Thickness(16) };
        body.Children.Add(new TextBlock { Text = $"{name} · {inventories.Length} เครื่อง", TextWrapping = TextWrapping.Wrap,
            FontWeight = Avalonia.Media.FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
        body.Children.Add(new TextBlock { Text = "โฟลเดอร์บนเครื่องผู้ใช้" });
        body.Children.Add(locations);
        body.Children.Add(new TextBlock { Text = @"โฟลเดอร์ย่อย เช่น งานคอม\สัปดาห์ที่ 1 (ไม่บังคับ)", TextWrapping = TextWrapping.Wrap });
        body.Children.Add(sub);
        body.Children.Add(preview);
        body.Children.Add(error);
        body.Children.Add(confirm);
        var dialog = new Window { Title = "เลือกปลายทางไฟล์", Width = 555, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = body };
        new DesktopTheme { Dark = OwnerWindow.RequestedThemeVariant == Avalonia.Styling.ThemeVariant.Dark }.Apply(dialog);

        FileDestination? candidate = null;
        void Update()
        {
            var root = ((Choice<DeliveryRoot>)locations.SelectedItem!).Value;
            sub.IsEnabled = HasFolder(root);
            var subfolder = sub.IsEnabled ? (sub.Text?.Trim() ?? "") : "";
            var destination = new FileDestination(root, subfolder);
            var parts = destination.Parts();
            error.Text = parts is null ? "ระบุเฉพาะชื่อโฟลเดอร์ย่อยภายในโฟลเดอร์ที่เลือก" : "";
            confirm.IsEnabled = parts is not null;
            candidate = root == DeliveryRoot.Inbox && string.IsNullOrEmpty(subfolder) ? null : destination;
            preview.Text = string.Join(Environment.NewLine, inventories.Take(3).Select(row =>
            {
                var folder = row.Inventory?.Folders.FirstOrDefault(item => item.Root == root)?.Path ?? "โฟลเดอร์ไฟล์จากผู้ดูแล";
                var full = parts is { Length: > 0 } ? parts.Aggregate(folder, Path.Combine) : folder;
                return $"{row.Desk.Name} · {full}";
            }));
            if (inventories.Length > 3) preview.Text += Environment.NewLine + $"และอีก {inventories.Length - 3} เครื่อง";
        }

        locations.SelectionChanged += (_, _) => Update();
        sub.TextChanged += (_, _) => Update();
        Update();
        confirm.Click += (_, _) => dialog.Close(true);
        var confirmed = await dialog.ShowDialog<bool>(OwnerWindow);
        return (confirmed, candidate);
    }

    private Task<bool> Confirm(string message, string title)
    {
        var theme = new DesktopTheme { Dark = OwnerWindow.RequestedThemeVariant == Avalonia.Styling.ThemeVariant.Dark };
        var yes = theme.Action("ยืนยัน", "check-circle", true);
        var no = theme.Action("ยกเลิก", "close-circle");
        var dialog = new Window { Title = title, Width = 450, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = DesktopTheme.Box(theme.Surface, DesktopTheme.Column(14, theme.Text(message), DesktopTheme.Row(8, no, yes)),
                padding: new Thickness(18)) };
        theme.Apply(dialog);
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        return dialog.ShowDialog<bool>(OwnerWindow);
    }

    private async Task Request(Func<Task> request, string success, string? conflictMessage = null)
    {
        try
        {
            await request();
            if (!active) return;
            Feedback.Text = success;
            await ReadResults();
        }
        catch (HttpRequestException error)
        {
            if (active) WindowFeedback.Show(this, error.StatusCode switch
            {
                HttpStatusCode.InsufficientStorage => "พื้นที่สำหรับพักไฟล์บนเครื่องผู้ดูแลไม่พอ",
                HttpStatusCode.TooManyRequests => "คิวคำสั่งเต็ม ลองอีกครั้งหลังคำสั่งก่อนหน้าเสร็จ",
                HttpStatusCode.Conflict when conflictMessage is not null => conflictMessage,
                _ => "เซิร์ฟเวอร์ยังไม่พร้อมหรือปฏิเสธคำสั่ง"
            });
        }
        catch (IOException error) { if (active) WindowFeedback.Show(this, error.Message); }
        catch (OperationCanceledException) { if (active) WindowFeedback.Show(this, "การส่งคำสั่งหมดเวลา"); }
        catch (UnauthorizedAccessException) { if (active) WindowFeedback.Show(this, "เปิดไฟล์ที่เลือกไม่ได้"); }
    }

    private async Task ReadResults()
    {
        if (refreshing || !active) return;
        refreshing = true;
        try
        {
            var next = await api.Get<ActionResult[]>("api/teacher/tools/recent", lifetime.Token);
            if (!active || recent.SequenceEqual(next)) return;
            recent = next;
            ShowResults();
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
        finally { refreshing = false; }
    }

    private void ShowResults()
    {
        var batch = recent.FirstOrDefault()?.Batch;
        LatestResultsOnly.IsVisible = batch is not null && recent.Any(item => item.Batch != batch);
        var shown = batch is not null && LatestResultsOnly.IsChecked == true
            ? recent.Where(item => item.Batch == batch).ToArray() : recent;
        var desks = currentDesks.ToDictionary(desk => desk.Id);
        string Status(ActionResult item) => (item.Status is "queued" or "sent") && item.Action is not ("Wake" or "UpdateProgram") &&
            desks.GetValueOrDefault(item.Device)?.Online == false
            ? "offline"
            : item.Status;
        var counts = shown.GroupBy(Status).ToDictionary(group => group.Key, group => group.Count());
        var summary = new (string Label, int Count)[]
        {
            ("สำเร็จ", counts.GetValueOrDefault("done")), ("ส่งแล้ว", counts.GetValueOrDefault("submitted")),
            ("รอผล", counts.GetValueOrDefault("queued") + counts.GetValueOrDefault("sent")),
            ("ออฟไลน์", counts.GetValueOrDefault("offline")),
            ("ไม่สำเร็จ", counts.GetValueOrDefault("failed") + counts.GetValueOrDefault("expired"))
        };
        ResultSummary.Text = string.Join(" · ", summary.Where(item => item.Count > 0)
            .Select(item => $"{item.Label} {item.Count}"));
        ResultSummary.IsVisible = shown.Length > 0;
        Results.ItemsSource = shown.Select(item => new ResultRow(item.Time.ToLocalTime().ToString("HH:mm:ss"),
            desks.GetValueOrDefault(item.Device)?.Name ?? item.Device.ToUpperInvariant(), Caption(item.Action), Status(item) switch
            {
                "queued" when item.Action == "UpdateProgram" => "รอคิวอัปเดต", "queued" => "รอเครื่องรับ",
                "sent" when item.Action == "UpdateProgram" => "กำลังอัปเดต", "sent" => "รอผลจากเครื่อง",
                "done" when item.Action == "ReceiveFile" => "รับไฟล์แล้ว",
                "done" when item.Action == "SetWallpaper" => "ตั้งพื้นหลังแล้ว",
                "done" when item.Action is "Shutdown" or "Restart" or "OpenWeb" or "OpenApp" or
                    "DisconnectWindowsSession" or "LogOffWindowsSession" => "ส่งให้ Windows แล้ว",
                "done" => "สำเร็จ", "submitted" => "ส่งแล้ว", "offline" => "ออฟไลน์",
                "expired" => "หมดเวลารอผล", _ => "ไม่สำเร็จ"
            }, item.Detail, Status(item) is "done" or "submitted", Status(item) is "failed" or "expired" or "offline")).ToArray();
        Results.IsVisible = shown.Length > 0;
        EmptyResults.IsVisible = !Results.IsVisible;
    }

    private static string Caption(string kind) => kind switch
    {
        "OpenWeb" => "เปิดเว็บไซต์", "OpenApp" => "เปิดโปรแกรม", "Shutdown" => "ปิดเครื่อง",
        "Restart" => "เริ่มเครื่องใหม่", "Wake" => "เปิดเครื่อง", "SetVolume" or "AdjustVolume" => "ปรับระดับเสียง",
        "SetMute" => "เปิดหรือปิดเสียง", "ReceiveFile" => "ส่งไฟล์", "AllowGuest" => "อนุญาตเข้าใช้งาน",
        "SetWallpaper" => "ตั้งพื้นหลัง Desktop", "SignOut" => "ออกจาก SLC LabLink",
        "CloseOpenApps" => "ปิดโปรแกรมที่เปิดอยู่", "UpdateProgram" => "อัปเดตโปรแกรม",
        "DisconnectWindowsSession" => "ตัดการเชื่อมต่อเซสชัน Windows", "LogOffWindowsSession" => "ออกจาก Windows",
        "ForceCloseOpenApps" => "บังคับปิดโปรแกรม", "ShowDesktop" => "แสดงเดสก์ท็อป", _ => kind
    };

        private void OnListen(object sender, RoutedEventArgs e)
    {
        if (Selected() is not [{ Online: true, Management: true } desk])
        {
            Listening.Text = "เลือกเครื่องออนไลน์ที่อัปเดตแล้วหนึ่งเครื่อง";
            return;
        }
        if (active) audio.Start(this, desk.Id, desk.Name);
    }

    private void OnStopListen(object sender, RoutedEventArgs e)
    {
        audio.Stop(this);
        Listening.Text = "";
    }

    private void OnAudioChanged() => Listening.Text = audio.Message(this);
}
