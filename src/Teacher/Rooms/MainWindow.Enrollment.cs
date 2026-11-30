using System.Net;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Threading;
using Classroom.Client;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private readonly HashSet<Guid> shownEnrollmentRequests = [];
    private EnrollmentRequest[] enrollmentRequests = [];
    private bool refreshingEnrollment;
    private bool enrollmentDialogOpen;

    private async Task RefreshEnrollment()
    {
        if (closing || !signedIn || refreshingEnrollment || api is not { Token: { } token } service) return;
        refreshingEnrollment = true;
        try
        {
            var requests = await service.Get<EnrollmentRequest[]>("api/teacher/enrollment", lifetime.Token);
            if (closing || !signedIn || service.Token != token || requests.SequenceEqual(enrollmentRequests)) return;
            enrollmentRequests = requests;
            shownEnrollmentRequests.IntersectWith(requests.Select(request => request.Id));
            ShowEnrollmentPrompt();
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException) { }
        finally { refreshingEnrollment = false; }
    }

    private void ClearEnrollmentRequests()
    {
        enrollmentRequests = [];
        shownEnrollmentRequests.Clear();
    }

    private void ShowEnrollmentPrompt()
    {
        if (closing || !signedIn || !IsActive || enrollmentDialogOpen ||
            !enrollmentRequests.Any(request => !shownEnrollmentRequests.Contains(request.Id))) return;
        shownEnrollmentRequests.UnionWith(enrollmentRequests.Select(request => request.Id));
        _ = EnrollmentDialog();
    }

    private static string EnrollmentDisplayName(EnrollmentRequest request) =>
        request.StationName ?? request.ComputerName ?? request.DeviceId.ToUpperInvariant();

    private async Task EnrollmentDialog()
    {
        if (enrollmentDialogOpen) return;
        if (api is not { Token: not null } service)
        {
            ShowFeedback("เข้าสู่ระบบก่อนจับคู่เครื่องผู้ใช้");
            return;
        }
        using var session = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var stop = session.Token;
        var pending = new ListBox { MinHeight = 62, MaxHeight = 220 };
        pending.ItemTemplate = new FuncDataTemplate<EnrollmentRequest>((item, _) => item is null ? null :
            Row(10, DeviceMark(online: true), Column(2, theme.Text(EnrollmentDisplayName(item), 16, bold: true),
                theme.Text(string.Join(" · ", new[]
                {
                    item.StationName is not null && item.ComputerName != item.StationName ? item.ComputerName : null,
                    item.RoomName, item.Address
                }.OfType<string>()), 13, theme.Muted))));
        var feedback = theme.Text("กำลังอ่านคำขอ…", 14, theme.Muted);
        var deny = theme.Action("ปฏิเสธ", "close-circle");
        var approve = theme.Action("ยอมรับ", "check-circle", true);
        var actions = Row(8, deny, approve);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var dialog = Dialog("จับคู่เครื่องผู้ใช้", Column(10, theme.Text("จับคู่เครื่องผู้ใช้", 24, bold: true),
            theme.Text("เลือกเครื่องที่ต้องการยอมรับหรือปฏิเสธ", 14, theme.Muted),
            pending, feedback, actions));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        EnrollmentRequest[] previous = [];
        var working = false;
        var reading = false;
        var loaded = false;
        var replacingItems = false;
        Guid? selectedRequest = null;
        void UpdateButtons()
        {
            pending.IsEnabled = !working;
            var item = pending.SelectedItem as EnrollmentRequest;
            deny.IsEnabled = !working && item is not null;
            approve.IsEnabled = deny.IsEnabled && (item is { ApprovalWithoutCode: true } or { Comparison: not null });
        }
        void UpdateSelection()
        {
            var item = pending.SelectedItem as EnrollmentRequest;
            selectedRequest = item?.Id;
            UpdateButtons();
        }
        async Task RefreshRequests()
        {
            if (reading || stop.IsCancellationRequested) return;
            reading = true;
            try
            {
                var list = await service.Get<EnrollmentRequest[]>("api/teacher/enrollment", stop);
                if (stop.IsCancellationRequested) return;
                shownEnrollmentRequests.UnionWith(list.Select(item => item.Id));
                var changed = !list.SequenceEqual(previous);
                if (changed)
                {
                    previous = list;
                    replacingItems = true;
                    try
                    {
                        pending.ItemsSource = list;
                        pending.SelectedItem = list.FirstOrDefault(item => item.Id == selectedRequest)
                            ?? (list.Length == 1 ? list[0] : null);
                    }
                    finally { replacingItems = false; }
                    UpdateSelection();
                }
                if (!working && (!loaded || changed))
                    feedback.Text = list.Length == 0 ? "ยังไม่มีคำขอจากเครื่องผู้ใช้" : $"รอการตอบรับ {list.Length} รายการ";
                loaded = true;
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
            {
                if (!stop.IsCancellationRequested) feedback.Text = "อ่านคำขอไม่ได้ ตรวจการเชื่อมต่อและรุ่นของเซิร์ฟเวอร์";
            }
            finally { reading = false; }
        }
        async Task Decide(bool allow)
        {
            if (working || pending.SelectedItem is not EnrollmentRequest item || allow && !approve.IsEnabled) return;
            working = true;
            UpdateButtons();
            try
            {
                var code = allow && !item.ApprovalWithoutCode ? item.Comparison : null;
                await service.Post($"api/teacher/enrollment/{item.Id}", new EnrollmentDecision(allow, code), stop);
                await RefreshRequests();
                await RefreshEnrollment();
                feedback.Text = allow ? $"ยอมรับ {EnrollmentDisplayName(item)} แล้ว" : "ปฏิเสธคำขอแล้ว";
            }
            catch (HttpRequestException error)
            {
                feedback.Text = error.StatusCode switch
                {
                    HttpStatusCode.BadRequest => "เซิร์ฟเวอร์ไม่รับคำขอนี้ ตรวจรุ่นของเซิร์ฟเวอร์",
                    HttpStatusCode.NotFound => "คำขอหมดอายุหรือได้รับการดำเนินการแล้ว",
                    HttpStatusCode.Conflict => item.RoomName is not null ? "ห้องนี้ไม่มีรหัสเครื่องว่าง" : "รหัสเครื่องนี้มีเครื่องอื่นจับคู่อยู่แล้ว",
                    HttpStatusCode.UnprocessableEntity => "โปรไฟล์เครื่องในเซิร์ฟเวอร์ใช้ไม่ได้",
                    _ => "ส่งผลการอนุมัติไม่สำเร็จ"
                };
            }
            catch (OperationCanceledException) { }
            finally
            {
                working = false;
                UpdateButtons();
            }
        }
        pending.SelectionChanged += (_, _) => { if (!replacingItems) UpdateSelection(); };
        deny.Click += async (_, _) => await Decide(false);
        approve.Click += async (_, _) => await Decide(true);
        timer.Tick += async (_, _) => await RefreshRequests();
        dialog.Opened += async (_, _) => { timer.Start(); await RefreshRequests(); };
        dialog.Closed += (_, _) => { timer.Stop(); session.Cancel(); };
        UpdateButtons();
        enrollmentDialogOpen = true;
        try { await dialog.ShowDialog(this); }
        finally
        {
            enrollmentDialogOpen = false;
            await RefreshEnrollment();
        }
    }

    private async Task PairedStationsDialog(Window owner)
    {
        if (api is not { Token: not null } service) return;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var stop = session.Token;
        string PairedName(StationPairing item) => desks.FirstOrDefault(desk => desk.Id == item.DeviceId)?.Name
            ?? item.AdministratorName ?? item.DeviceId.ToUpperInvariant();
        var list = new ListBox { MinHeight = 90, MaxHeight = 250 };
        list.ItemTemplate = new FuncDataTemplate<StationPairing>((item, _) => item is null ? null :
            Row(10, DeviceMark(online: true), Column(2, theme.Text(PairedName(item), 16, bold: true),
                theme.Text(item.PairedAt is { } time ? $"{item.Address} · {time.ToLocalTime():g}" : "เครื่องที่เชื่อมต่อจากรุ่นเดิม",
                    13, theme.Muted))));
        var status = theme.Text("กำลังอ่านรายการ…", 14, theme.Muted);
        var refresh = theme.Action("รีเฟรช", "refresh");
        var release = theme.Action("ยกเลิกการจับคู่", "close-circle");
        release.IsEnabled = false;
        var close = theme.Action("ปิด", "alt-arrow-left");
        var dialog = Dialog("เครื่องที่จับคู่แล้ว", Column(10, theme.Text("เครื่องที่จับคู่แล้ว", 24, bold: true),
            theme.Text("เลือกเครื่องที่ต้องการเปลี่ยน แล้วปล่อยรหัสเดิมให้เครื่องใหม่จับคู่ได้", 14, theme.Muted),
            list, status, Row(8, close, refresh, release)));
        async Task Load(string? message = null)
        {
            refresh.IsEnabled = release.IsEnabled = false;
            try
            {
                var selected = (list.SelectedItem as StationPairing)?.PairingId;
                var items = await service.Get<StationPairing[]>("api/teacher/pairings", stop);
                if (stop.IsCancellationRequested) return;
                list.ItemsSource = items.OrderBy(PairedName, StringComparer.CurrentCultureIgnoreCase).ToArray();
                list.SelectedItem = items.FirstOrDefault(item => item.PairingId == selected);
                status.Text = message ?? (items.Length == 0 ? "ยังไม่มีเครื่องที่จับคู่" : $"จับคู่แล้ว {items.Length} เครื่อง");
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
            {
                if (!stop.IsCancellationRequested) status.Text = "อ่านรายการไม่ได้ ตรวจการเชื่อมต่อกับเซิร์ฟเวอร์";
            }
            finally
            {
                refresh.IsEnabled = true;
                release.IsEnabled = list.SelectedItem is StationPairing;
            }
        }
        list.SelectionChanged += (_, _) => release.IsEnabled = refresh.IsEnabled && list.SelectedItem is StationPairing;
        refresh.Click += async (_, _) => await Load();
        close.Click += (_, _) => dialog.Close();
        dialog.Opened += async (_, _) => await Load();
        dialog.Closed += (_, _) => session.Cancel();
        release.Click += async (_, _) =>
        {
            if (list.SelectedItem is not StationPairing item) return;
            var id = PairedName(item);
            var yes = theme.Action("ยืนยันการยกเลิก", "check-circle", true);
            var no = theme.Action("ย้อนกลับ", "alt-arrow-left");
            var confirm = Dialog($"ยกเลิกการจับคู่ {id}", Column(12, theme.Text($"ยกเลิกการจับคู่ {id} หรือไม่", 23, bold: true),
                theme.Text("เครื่องเดิมจะติดต่อเซิร์ฟเวอร์ด้วยคีย์เดิมไม่ได้ หลังจากนั้นเครื่องใหม่จะขอจับคู่ด้วยรหัสนี้ได้", 14),
                Row(8, no, yes)));
            yes.Click += (_, _) => confirm.Close(true);
            no.Click += (_, _) => confirm.Close(false);
            if (!await confirm.ShowDialog<bool>(dialog)) return;
            refresh.IsEnabled = release.IsEnabled = false;
            try
            {
                await service.Post($"api/teacher/pairings/{item.DeviceId}/release", new ReleaseStationPairing(item.PairingId), stop);
                deskLocks.Remove(item.DeviceId);
                timedDeskLocks.Remove(item.DeviceId);
                if (viewer?.DeviceId == item.DeviceId) viewer.Close();
                await Refresh();
                await Load($"ยกเลิกการจับคู่ {id} แล้ว พร้อมจับคู่เครื่องใหม่");
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Conflict)
            {
                await Load("รายการจับคู่เปลี่ยนแล้ว กรุณาเลือกเครื่องอีกครั้ง");
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
            {
                if (!stop.IsCancellationRequested) status.Text = "ยกเลิกการจับคู่ไม่สำเร็จ ลองอีกครั้ง";
            }
            finally
            {
                refresh.IsEnabled = true;
                release.IsEnabled = list.SelectedItem is StationPairing;
            }
        };
        await dialog.ShowDialog(owner);
    }
}
