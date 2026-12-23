using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Classroom.Teacher;

// Only share a window while it still belongs to the application selected by the administrator.
internal readonly record struct BroadcastSource(nint Handle, uint ProcessId)
{
    public static List<(BroadcastSource Source, string Title)> ListWindows()
    {
        var options = new List<(BroadcastSource, string)> { (default, "หน้าจอหลักทั้งจอ") };
        var text = new StringBuilder(512);
        // A single browser process can own several top-level windows, including a detached tab.
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || GetWindow(window, 4 /* GW_OWNER */) != 0 ||
                GetWindowThreadProcessId(window, out var pid) == 0 || pid == Environment.ProcessId ||
                (GetWindowLongW(window, -20 /* GWL_EXSTYLE */) & 0x80 /* WS_EX_TOOLWINDOW */) != 0 ||
                (DwmGetWindowAttribute(window, 14 /* DWMWA_CLOAKED */, out var cloaked, sizeof(int)) == 0 && cloaked != 0) ||
                GetWindowTextW(window, text, text.Capacity) == 0) return true;
            var title = text.ToString().Trim();
            if (title.Length > 0) options.Add((new BroadcastSource(window, pid), title));
            return true;
        }, 0);
        return options;
    }

    public string? Problem
    {
        get
        {
            if (Handle == 0) return null;
            if (GetWindowThreadProcessId(Handle, out var owner) == 0 || owner != ProcessId)
                return "หน้าต่างที่แชร์ปิดแล้ว กรุณาหยุดแชร์และเลือกหน้าต่างใหม่";
            return IsIconic(Handle) || !IsWindowVisible(Handle)
                ? "พักการแชร์ชั่วคราว · เปิดหน้าต่างที่ย่อหรือซ่อนไว้เพื่อส่งภาพต่อ" : null;
        }
    }

    // A completely covered browser may have suspended its compositor. Raise it once on
    // explicit selection, never on background retries or after the user switches apps.
    public void Present()
    {
        if (Handle != 0 && Problem is null) SetForegroundWindow(Handle);
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);
    private delegate bool EnumWindowCallback(nint window, nint data);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowCallback callback, nint data);
    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint window, StringBuilder title, int capacity);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, uint attribute, out int value, int size);
}
