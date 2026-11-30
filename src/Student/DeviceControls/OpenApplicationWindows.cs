using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Classroom.Client;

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
        "SearchHost", "SearchApp", "SearchUI", "TextInputHost"
    };

    internal static (int Requested, int Failed) RequestClose(CancellationToken stop) =>
        SendCloseRequests(FindOpenWindows(), stop);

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

    private static (int Requested, int Failed) SendCloseRequests(IEnumerable<(nint Handle, uint ProcessId)> windows, CancellationToken stop)
    {
        int requested = 0, failed = 0;
        foreach (var (window, owner) in windows)
        {
            stop.ThrowIfCancellationRequested();
            if (GetWindowThreadProcessId(window, out var pid) == 0 || owner != pid) continue;
            if (PostMessageW(window, CloseMessage, 0, 0)) requested++;
            else if (GetWindowThreadProcessId(window, out pid) != 0 && owner == pid) failed++;
        }
        return (requested, failed);
    }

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
