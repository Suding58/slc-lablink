using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Classroom.Student;

internal sealed class ForegroundEvents : IDisposable
{
    private readonly ForegroundCallback callback;
    private readonly nint hook;

    public ForegroundEvents(Action<string> activity)
    {
        callback = (_, _, window, _, _, _, _) =>
        {
            if (ProcessName(window) is { } name) activity(name);
        };
        hook = SetWinEventHook(3, 3, 0, callback, 0, 0, 0);
    }

    public bool Available => hook != nint.Zero;
    public static string? Current() => ProcessName(GetForegroundWindow());
    public static nint ForegroundWindow() => GetForegroundWindow();
    public static bool VisibleWindow(nint window) => window != 0 && IsWindowVisible(window) && !IsIconic(window);

    public static Rectangle BrowserContent(nint window)
    {
        var origin = Point.Empty;
        if (window == 0 || window != GetForegroundWindow() || IsIconic(window) ||
            !GetClientRect(window, out var rect) || !ClientToScreen(window, ref origin)) return Rectangle.Empty;
        var client = new Rectangle(origin.X, origin.Y, rect.Right, rect.Bottom);
        // In F11 the whole client is web content. Otherwise leave the tabs
        // and address bar accessible so a permitted site can be selected.
        if (client != Screen.FromHandle(window).Bounds)
        {
            var header = (int)(Math.Max(96u, GetDpiForWindow(window)) * 84 / 96);
            client.Y += header;
            client.Height -= header;
        }
        return client.Width > 0 && client.Height > 0 ? client : Rectangle.Empty;
    }

    public static Screen CurrentScreen()
    {
        var window = GetForegroundWindow();
        return window != 0 ? Screen.FromHandle(window) : Screen.FromPoint(Cursor.Position);
    }

    private static string? ProcessName(nint window)
    {
        if (window == 0) return null;
        GetWindowThreadProcessId(window, out var id);
        if (id == 0 || id == Environment.ProcessId) return null;
        try
        {
            using var process = Process.GetProcessById((int)id);
            var name = process.ProcessName;
            return name.Length <= 120 &&
                name is not ("explorer" or "ShellExperienceHost" or "StartMenuExperienceHost") ? name : null;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (hook != nint.Zero) UnhookWinEvent(hook);
    }

    private delegate void ForegroundCallback(nint hook, uint code, nint window, int objectId,
        int child, uint thread, uint milliseconds);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint first, uint last, nint module, ForegroundCallback callback,
        uint process, uint thread, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out Rectangle rect);
    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint window, ref Point origin);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
}

internal static class DesktopInput
{
    private static readonly (nint Handle, string Shape)[] StandardCursors =
        new (int Id, string Shape)[] { (32513, "text"), (32649, "link"), (32515, "crosshair"),
            (32514, "wait"), (32650, "wait"), (32644, "resize-ew"), (32645, "resize-ns"), (32646, "move") }
        .Select(entry => (LoadCursor(0, entry.Id), entry.Shape)).ToArray();

    internal static Classroom.Client.ScreenCursor ReadCursor()
    {
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (Screen.PrimaryScreen is not { } screen || !GetCursorInfo(ref info) ||
            (info.Flags & 1) == 0 || !screen.Bounds.Contains(info.Position)) return new(0, 0, false);
        var shape = StandardCursors.FirstOrDefault(entry => entry.Handle != 0 && entry.Handle == info.Handle).Shape ?? "arrow";
        var bounds = screen.Bounds;
        return new((double)(info.Position.X - bounds.Left) / Math.Max(1, bounds.Width - 1),
            (double)(info.Position.Y - bounds.Top) / Math.Max(1, bounds.Height - 1), true, shape);
    }

    public static void Apply(Classroom.Client.InputAction action)
    {
        var primary = Screen.PrimaryScreen;
        if (primary is null || !action.Valid()) return;
        switch (action.Kind)
        {
            case "move":
                Position(primary.Bounds, action.X, action.Y);
                break;
            case "click" or "right":
                if (!Position(primary.Bounds, action.X, action.Y)) return;
                var flags = action.Kind == "click" ? (Down: 2u, Up: 4u) : (Down: 8u, Up: 16u);
                Send([Mouse(flags.Down), Mouse(flags.Up)]);
                break;
            case "wheel":
                if (Position(primary.Bounds, action.X, action.Y))
                    Send([Mouse(0x0800, data: unchecked((uint)(action.Wheel * 120)))]);
                break;
            case "drag":
                if (!Position(primary.Bounds, action.X, action.Y)) return;
                var dx = (int)Math.Round(action.EndX * 65535);
                var dy = (int)Math.Round(action.EndY * 65535);
                // Queue press, move, and release together so ending control can't leave a button held.
                if (Send([Mouse(0x0002), Mouse(0x8001, dx, dy), Mouse(0x0004)]) is 1 or 2)
                    Send([Mouse(0x0004)]);
                break;
            case "key":
                var key = (ushort)action.Key;
                Send([Keyboard(key), Keyboard(key, up: true)]);
                break;
            case "paste":
                try
                {
                    var data = new DataObject();
                    data.SetText(action.ClipboardText!, TextDataFormat.UnicodeText);
                    Clipboard.SetDataObject(data, copy: true, retryTimes: 4, retryDelay: 15);
                    if (Send([Keyboard(0x11), Keyboard(0x56), Keyboard(0x56, up: true), Keyboard(0x11, up: true)]) is > 0 and < 4)
                        Send([Keyboard(0x56, up: true), Keyboard(0x11, up: true)]);
                }
                catch (ExternalException error) { Program.Journal.Write("remote_clipboard_failed", error: error); }
                break;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public int Flags;
        public nint Handle;
        public Point Position;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CursorInfo info);

    [DllImport("user32.dll")]
    private static extern nint LoadCursor(nint instance, nint resource);

    private static uint Send(NativeInput[] items) => SendInput((uint)items.Length, items, Marshal.SizeOf<NativeInput>());

    private static bool Position(Rectangle screen, double x, double y) =>
        SetCursorPos(screen.Left + (int)Math.Round(x * (screen.Width - 1)),
            screen.Top + (int)Math.Round(y * (screen.Height - 1)));

    private static NativeInput Mouse(uint flags, int x = 0, int y = 0, uint data = 0) =>
        new() { Data = new() { Mouse = new() { Flags = flags, X = x, Y = y, Wheel = data } } };

    private static NativeInput Keyboard(ushort key, bool up = false) =>
        new() { Type = 1, Data = new() { Key = new() { Code = key, Flags = up ? 2u : 0u } } };

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyInput Key;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Wheel, Flags, Time;
        public nint Extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyInput
    {
        public ushort Code, Scan;
        public uint Flags, Time;
        public nint Extra;
    }

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, NativeInput[] items, int itemSize);
    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);
}
