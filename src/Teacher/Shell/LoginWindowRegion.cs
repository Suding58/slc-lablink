using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;

namespace Classroom.Teacher;

internal sealed class LoginWindowRegion
{
    internal const int Radius = 27;
    private (int Width, int Height, int Diameter)? applied;

    public void Apply(Window window)
    {
        if (window.TryGetPlatformHandle() is not { Handle: var handle } ||
            !GetWindowRect(handle, out var bounds)) return;

        var size = (Width: bounds.Right - bounds.Left, Height: bounds.Bottom - bounds.Top,
            Diameter: (int)Math.Round(Radius * 2 * window.RenderScaling));
        if (size.Width <= 0 || size.Height <= 0 || applied == size) return;
        var region = CreateRoundRectRgn(0, 0, size.Width + 1, size.Height + 1, size.Diameter, size.Diameter);
        if (region == 0) return;

        // Windows takes ownership on success. Cache first to avoid reapplying on the resulting size notification.
        var previous = applied;
        applied = size;
        if (SetWindowRgn(handle, region, window.IsVisible) == 0)
        {
            applied = previous;
            DeleteObject(region);
        }
    }

    public void Clear(Window window)
    {
        if (applied is not null && window.TryGetPlatformHandle() is { Handle: var handle } &&
            SetWindowRgn(handle, 0, window.IsVisible) != 0)
            applied = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint window, nint region, bool redraw);
    [DllImport("gdi32.dll")] private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
}
