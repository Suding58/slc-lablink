using System.Runtime.InteropServices;
using Classroom.Client;

namespace Classroom.Student;

internal sealed class ClassroomLocks : IDisposable
{
    private const int KeyboardHook = 13;
    private const int MouseHook = 14;
    private static readonly TimeSpan ConnectionLease = TimeSpan.FromSeconds(5);
    private readonly List<StatusBadge> banners = [];
    private readonly HookCallback mouseCallback;
    private readonly HookCallback keyboardCallback;
    private long expiresAt;
    private StationLocks restore;
    private bool presenting;
    public bool Timed { get; private set; }
    private nint mouse;
    private nint keyboard;

    public ClassroomLocks()
    {
        mouseCallback = (code, message, data) => Filter(mouse, code, message, data);
        keyboardCallback = (code, message, data) => Filter(keyboard, code, message, data);
    }

    public StationLocks Applied { get; private set; }

    public void Set(StationLocks requested, int? durationSeconds = null, StationLocks restoreOnExpiry = StationLocks.None,
        bool presentationAboveLock = false)
    {
        if (requested == StationLocks.None)
        {
            Release();
            return;
        }

        presenting = presentationAboveLock;
        Timed = durationSeconds is > 0;
        restore = Timed ? restoreOnExpiry : StationLocks.None;
        expiresAt = Environment.TickCount64 + (Timed ? 1000L * durationSeconds!.Value : (long)ConnectionLease.TotalMilliseconds);
        var screen = requested.HasFlag(StationLocks.Screen);
        SetHook(ref mouse, MouseHook, mouseCallback, screen || requested.HasFlag(StationLocks.Mouse));
        SetHook(ref keyboard, KeyboardHook, keyboardCallback, screen || requested.HasFlag(StationLocks.Keyboard));
        if (screen && (mouse == 0 || keyboard == 0))
        {
            screen = false;
            SetHook(ref mouse, MouseHook, mouseCallback, requested.HasFlag(StationLocks.Mouse));
            SetHook(ref keyboard, KeyboardHook, keyboardCallback, requested.HasFlag(StationLocks.Keyboard));
        }

        Applied = screen ? requested :
            (mouse == 0 ? StationLocks.None : StationLocks.Mouse) |
            (keyboard == 0 ? StationLocks.None : StationLocks.Keyboard);
        ShowBanners(Applied);
    }

    public void Expire()
    {
        if (Applied != StationLocks.None && Environment.TickCount64 >= expiresAt) Set(restore, presentationAboveLock: presenting);
    }

    public void RaiseBanners()
    {
        foreach (var banner in banners) banner.KeepAbovePresentation();
    }

    public void Release()
    {
        expiresAt = 0;
        restore = StationLocks.None;
        Timed = false;
        presenting = false;
        SetHook(ref mouse, MouseHook, mouseCallback, false);
        SetHook(ref keyboard, KeyboardHook, keyboardCallback, false);
        Applied = StationLocks.None;
        ClearBanners();
    }

    private void ShowBanners(StationLocks locks)
    {
        if (locks == StationLocks.None)
        {
            ClearBanners();
            return;
        }

        var screen = locks.HasFlag(StationLocks.Screen);
        var (title, detail, icons) = locks switch
        {
            _ when screen => ("ผู้ดูแลล็อกหน้าจอ", "รอผู้ดูแลปลดล็อกเพื่อใช้งานต่อ", new[] { "lock-keyhole" }),
            StationLocks.Mouse => ("ผู้ดูแลล็อกเมาส์", "ยังใช้คีย์บอร์ดได้ตามปกติ", new[] { "mouse" }),
            StationLocks.Keyboard => ("ผู้ดูแลล็อกคีย์บอร์ด", "ยังใช้เมาส์ได้ตามปกติ", new[] { "keyboard" }),
            _ => ("ผู้ดูแลล็อกเมาส์และคีย์บอร์ด", "รอผู้ดูแลปลดล็อกเพื่อใช้งานต่อ", new[] { "mouse", "keyboard" })
        };
        var area = Screen.PrimaryScreen?.WorkingArea ?? SystemInformation.WorkingArea;
        var bounds = screen
            ? Screen.AllScreens.Where(display => !presenting || !display.Primary).Select(display => display.Bounds).ToArray()
            : [RestrictionNotice.BannerBounds(area)];
        if (banners.Select(banner => banner.Bounds).SequenceEqual(bounds) && banners.All(banner => banner.Text == title))
            return;

        ClearBanners();
        foreach (var rectangle in bounds)
        {
            var window = new RestrictionNotice(title, detail, icons, rectangle, fullScreen: screen);
            banners.Add(window);
            window.Show();
        }
    }

    private void ClearBanners()
    {
        foreach (var banner in banners) banner.Dispose();
        banners.Clear();
    }

    private nint Filter(nint hook, int code, nint message, nint data) =>
        hook != 0 && code == 0 && Environment.TickCount64 < expiresAt ? 1 : CallNextHookEx(0, code, message, data);

    private static void SetHook(ref nint handle, int type, HookCallback callback, bool enabled)
    {
        if (enabled && handle == 0)
            handle = SetWindowsHookEx(type, callback, GetModuleHandle(null), 0);
        else if (!enabled && handle != 0)
        {
            var previous = handle;
            handle = 0;
            UnhookWindowsHookEx(previous);
        }
    }

    public void Dispose() => Release();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint HookCallback(int code, nint message, nint data);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", ExactSpelling = true)]
    private static extern nint SetWindowsHookEx(int type, HookCallback callback, nint module, uint thread);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandle(string? name);
}
