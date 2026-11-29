using System.Diagnostics;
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
        if (advertised != next.Id || attempted == next.Id) return;
        attempted = next.Id;
        banner.Hide();
        try
        {
            var confirmed = await api.Post<DeviceAction>($"api/station/workflow/power/{next.Id:D}/claim", new { }, stop);
            var success = confirmed == next.Action && await WindowsPower(confirmed, stop);
            await api.Post("api/station/workflow/power/report", new PowerReceipt(next.Id, success), stop);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException or
            System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            try { await api.Post("api/station/workflow/power/report", new PowerReceipt(next.Id, false), stop); }
            catch (Exception reportError) when (reportError is HttpRequestException or OperationCanceledException) { }
        }
    }

    internal static async Task<bool> WindowsPower(DeviceAction action, CancellationToken stop)
    {
        if (action is not (DeviceAction.Shutdown or DeviceAction.Restart)) return false;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"))
            { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(action == DeviceAction.Restart ? "/r" : "/s");
        start.ArgumentList.Add("/t");
        start.ArgumentList.Add("0");
        using var process = Process.Start(start);
        if (process is null) return false;
        await process.WaitForExitAsync(stop);
        return process.ExitCode == 0;
    }

    public void Dispose()
    {
        banner.Dispose();
        title.Dispose();
    }
}