using System.Net;
using Classroom.Client;

namespace Classroom.Student;

internal sealed class PowerCountdown : IDisposable
{
    private readonly StatusBadge banner = new()
    {
        FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, TopMost = true,
        BackColor = Color.FromArgb(36, 43, 59), Size = new Size(410, 74),
        StartPosition = FormStartPosition.Manual
    };
    private readonly Label title = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.White,
        Font = new Font("Segoe UI", 12, FontStyle.Bold)
    };
    private Guid? advertised;
    private Guid? attempted;
    private PowerReceipt? receipt;
    private bool updating;
    private long deadline;
    private DeviceAction action;

    public void Tick()
    {
        if (advertised is null) return;
        var seconds = Math.Max(0, (int)Math.Ceiling((deadline - Environment.TickCount64) / 1000d));
        if (seconds == 0)
        {
            banner.Hide();
            return;
        }
        title.Text = $"{(action == DeviceAction.Restart ? "เริ่มเครื่องใหม่" : "ปิดเครื่อง")} ใน {seconds} วินาที\nโปรดบันทึกงาน";
        banner.KeepAbovePresentation();
    }

    public async Task Update(PowerOrder? next, ClassroomApi api, CancellationToken stop)
    {
        if (updating) return;
        updating = true;
        try
        {
            await FlushReceipt(api, stop);
            await UpdateCountdown(next, api, stop);
        }
        finally { updating = false; }
    }

    private async Task UpdateCountdown(PowerOrder? next, ClassroomApi api, CancellationToken stop)
    {
        if (next is null)
        {
            advertised = null;
            banner.Hide();
            return;
        }
        if (next.SecondsLeft > 0 && next.Id != attempted)
        {
            deadline = Environment.TickCount64 + next.SecondsLeft * 1000L;
            action = next.Action;
            advertised = next.Id;
            if (!banner.Visible)
            {
                var bounds = Screen.PrimaryScreen!.WorkingArea;
                banner.Location = new Point(bounds.Left + (bounds.Width - banner.Width) / 2, bounds.Top + 12);
                if (!banner.Controls.Contains(title)) banner.Controls.Add(title);
                banner.Show();
            }
            Tick();
            return;
        }
        // Require a countdown to have been shown and a fresh server claim before touching Windows.
        if (next.ServiceManaged || advertised != next.Id || attempted == next.Id) return;
        attempted = next.Id;
        banner.Hide();
        DeviceAction confirmed;
        try
        {
            confirmed = await api.Post<DeviceAction>($"api/station/workflow/power/{next.Id:D}/claim", new { }, stop);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or System.Text.Json.JsonException)
        {
            if (!stop.IsCancellationRequested) Program.Journal.Write("power_claim_failed", error: error);
            return;
        }
        if (stop.IsCancellationRequested) return;

        var block = PowerBlockReason.None;
        int? windowsError = confirmed == next.Action ? WindowsPower.Request(confirmed, api.Origin, out block) : null;
        receipt = new(next.Id, windowsError == 0, windowsError is > 0 && block == PowerBlockReason.None ? windowsError : null, block);
        if (!receipt.Success) Program.Journal.Write("power_request_failed", reason: block != PowerBlockReason.None ? block.ToString() :
            windowsError is { } code ? $"Windows error {code}" : "Unexpected device action");
        await FlushReceipt(api, stop);
    }

    private async Task FlushReceipt(ClassroomApi api, CancellationToken stop)
    {
        if (receipt is null) return;
        try
        {
            await api.Post("api/station/workflow/power/report", receipt, stop);
            receipt = null;
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
        { receipt = null; }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
    }

    public void Dispose()
    {
        banner.Dispose();
        title.Dispose();
    }
}
