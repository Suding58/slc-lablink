namespace Classroom.Client;

internal static class WindowCapture
{
    // Chrome and other composited applications can return a solid color through GDI.
    // Always bind to the selected HWND. A missing source must never expose the desktop.
    internal static string[] Input(nint window, int fps, string scale, bool cursor = true)
    {
        if (window == 0) throw new ArgumentException("A window is required.", nameof(window));
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362))
            return ["-f", "gdigrab", "-draw_mouse", cursor ? "1" : "0", "-framerate", fps.ToString(),
                "-i", $"hwnd={window.ToInt64()}", "-vf", scale];

        return ["-filter_complex",
            $"gfxcapture=hwnd={window.ToInt64()}:max_framerate={fps}:capture_cursor={(cursor ? 1 : 0)}" +
            $":display_border=1:resize_mode=scale_aspect,hwdownload,format=bgra,{scale}"];
    }
}
