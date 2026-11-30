using System.Net;
using System.Runtime.InteropServices;
using Classroom.Client;
using Microsoft.Win32.SafeHandles;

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
        if (advertised != next.Id || attempted == next.Id) return;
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

        int? windowsError = confirmed == next.Action ? WindowsPower(confirmed) : null;
        receipt = new(next.Id, windowsError == 0, windowsError is > 0 ? windowsError : null);
        if (!receipt.Success) Program.Journal.Write("power_request_failed", reason: windowsError is { } code
            ? $"Windows error {code}" : "Unexpected device action");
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

    internal static int WindowsPower(DeviceAction action)
    {
        const int invalidParameter = 87;
        const uint adjustAndQuery = 0x0020 | 0x0008;
        const uint enabled = 0x00000002;
        const uint plannedApplicationMaintenance = 0x80040001;
        if (action is not (DeviceAction.Shutdown or DeviceAction.Restart)) return invalidParameter;
        if (!OpenProcessToken(GetCurrentProcess(), adjustAndQuery, out var token)) return Marshal.GetLastPInvokeError();
        using (token)
        {
            if (!LookupPrivilegeValueW(null, "SeShutdownPrivilege", out var id)) return Marshal.GetLastPInvokeError();
            var privilege = new TokenPrivileges { Count = 1, Id = id, Attributes = enabled };
            var length = Marshal.SizeOf<TokenPrivileges>();
            var adjusted = AdjustTokenPrivileges(token, false, ref privilege, length, out var previous, out _);
            var error = Marshal.GetLastPInvokeError();
            if (!adjusted || error != 0) return error;
            try
            {
                // Leave time to acknowledge the request to the room server before Windows ends the session.
                return InitiateSystemShutdownExW(null, null, 5, false, action == DeviceAction.Restart, plannedApplicationMaintenance)
                    ? 0 : Marshal.GetLastPInvokeError();
            }
            finally
            {
                if (previous.Count != 0) AdjustTokenPrivileges(token, false, ref previous, length, out _, out _);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint Low;
        public int High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint Count;
        public Luid Id;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? systemName, string name, out Luid id);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TokenPrivileges privileges, int bufferLength, out TokenPrivileges previous, out int requiredLength);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitiateSystemShutdownExW(string? machine, string? message, uint timeout,
        [MarshalAs(UnmanagedType.Bool)] bool force, [MarshalAs(UnmanagedType.Bool)] bool restart, uint reason);

    public void Dispose()
    {
        banner.Dispose();
        title.Dispose();
    }
}
