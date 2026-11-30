using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Classroom.Client;
using Microsoft.Win32.SafeHandles;

namespace Classroom.Student;

internal static class OpenApplicationWindows
{
    private const uint CloseMessage = 0x0010;
    private const uint OwnerWindow = 4;
    private const int ExtendedStyle = -20;
    private const int ToolWindow = 0x00000080;
    private const int AppWindow = 0x00040000;
    private const int NoActivate = 0x08000000;
    private static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm", "LockApp", "LogonUI", "ShellExperienceHost", "ShellHost", "StartMenuExperienceHost",
        "SearchHost", "SearchApp", "SearchUI", "TextInputHost", "ApplicationFrameHost", "SystemSettings",
        "CredentialUIBroker", "consent", "Taskmgr", "SecurityHealthSystray"
    };

    private sealed record AppProcess(uint Id, string Name, DateTime? Started);

    internal static async Task<(int Closed, int Forced, string[] Remaining)> Close(bool force, CancellationToken stop)
    {
        var windows = FindOpenWindows();
        var apps = windows.Select(window => window.ProcessId).Distinct().Select(Describe).OfType<AppProcess>().ToArray();
        if (windows.Count == 0) return (0, 0, []);
        SendCloseRequests(windows, stop);
        await Task.Delay(1800, stop);
        var remaining = Remaining(apps);
        int forced = 0;
        if (force && remaining.Length > 0 && InteractiveDesktop.IsAvailable())
        {
            using var user = WindowsIdentity.GetCurrent();
            foreach (var app in remaining)
            {
                stop.ThrowIfCancellationRequested();
                if (TryForceClose(app, user.User)) forced++;
            }
            if (forced > 0)
            {
                await Task.Delay(350, stop);
                remaining = Remaining(apps);
            }
        }
        return (apps.Length - remaining.Length, forced, remaining.Select(app => app.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static AppProcess[] Remaining(AppProcess[] apps)
    {
        var visible = new HashSet<uint>();
        EnumWindows((window, _) =>
        {
            if (IsWindowVisible(window) && GetWindowThreadProcessId(window, out var id) != 0) visible.Add(id);
            return true;
        }, 0);
        return apps.Where(app => visible.Contains(app.Id) && Describe(app.Id) is { } current &&
            current.Name.Equals(app.Name, StringComparison.OrdinalIgnoreCase) &&
            (app.Started is null || current.Started == app.Started)).ToArray();
    }

    private static AppProcess? Describe(uint id)
    {
        try
        {
            using var process = Process.GetProcessById((int)id);
            var name = process.ProcessName;
            DateTime? started;
            try { started = process.StartTime; }
            catch (Win32Exception) { started = null; }
            return new(id, name, started);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception) { return null; }
    }

    private static bool TryForceClose(AppProcess app, SecurityIdentifier? user)
    {
        if (user is null || app.Started is null || app.Name.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
            !InteractiveDesktop.IsAvailable()) return false;
        try
        {
            using var process = Process.GetProcessById((int)app.Id);
            if (process.StartTime != app.Started || !OpenProcessToken(process.SafeHandle, 0x0008, out var token)) return false;
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            {
                const int tokenElevation = 20;
                if (identity.User is not { } owner || !user.Equals(owner) ||
                    !GetTokenInformation(token, tokenElevation, out var elevated, sizeof(int), out _) || elevated != 0)
                    return false;
                process.Kill();
                return true;
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
        { return false; }
    }

    private static List<(nint Handle, uint ProcessId)> FindOpenWindows()
    {
        using var current = Process.GetCurrentProcess();
        var session = current.SessionId;
        var shell = GetShellWindow();
        var windows = new List<(nint Handle, uint ProcessId)>();
        if (!EnumWindows((window, _) =>
        {
            if (window == shell || !IsWindowVisible(window)) return true;
            var style = GetWindowLongW(window, ExtendedStyle);
            if ((style & (ToolWindow | NoActivate)) != 0 ||
                (style & AppWindow) == 0 && GetWindow(window, OwnerWindow) != 0) return true;
            if (GetWindowThreadProcessId(window, out var pid) != 0 && pid != Environment.ProcessId &&
                IsApplication(window, pid, session))
                windows.Add((window, pid));
            return true;
        }, 0))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return windows;
    }

    private static bool IsApplication(nint window, uint pid, int session)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            if (process.SessionId != session) return false;
            var name = process.ProcessName;
            if (ShellProcesses.Contains(name) || name.StartsWith(ProductIdentity.Name, StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Classroom.", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!name.Equals("explorer", StringComparison.OrdinalIgnoreCase)) return true;
            // Explorer owns the desktop and taskbar as well as user-opened File Explorer windows.
            var windowClass = new StringBuilder(64);
            return GetClassNameW(window, windowClass, windowClass.Capacity) > 0 &&
                windowClass.ToString() is "CabinetWClass" or "ExploreWClass";
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static void SendCloseRequests(IEnumerable<(nint Handle, uint ProcessId)> windows, CancellationToken stop)
    {
        foreach (var (window, owner) in windows)
        {
            stop.ThrowIfCancellationRequested();
            if (GetWindowThreadProcessId(window, out var pid) == 0 || owner != pid) continue;
            PostMessageW(window, CloseMessage, 0, 0);
        }
    }

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int information, out int value, uint length, out uint required);

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool WindowCallback(nint window, nint parameter);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(WindowCallback callback, nint parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindow(nint window, uint relationship);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint window, StringBuilder name, int maxCount);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
}
