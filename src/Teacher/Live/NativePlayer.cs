using System.Runtime.InteropServices;
using System.Drawing;
using Avalonia.Controls;
using Avalonia.Platform;
using Microsoft.Web.WebView2.Core;

namespace Classroom.Teacher;

internal sealed class NativePlayer : NativeControlHost
{
    private readonly TaskCompletionSource<nint> handleReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SubclassProcedure subclass;
    private CoreWebView2Controller? controller;
    private Task<CoreWebView2>? initialization;
    private nint handle;
    private Window? owner;
    private bool present = true;
    private Color? background;

    public NativePlayer()
    {
        subclass = WindowMessage;
        Focusable = true;
        AttachedToVisualTree += (_, _) =>
        {
            owner = TopLevel.GetTopLevel(this) as Window;
            if (owner is not null) owner.PositionChanged += WindowMoved;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (owner is not null) owner.PositionChanged -= WindowMoved;
            owner = null;
        };
    }

    public Task<CoreWebView2> Initialize(CoreWebView2Environment environment) =>
        initialization ??= InitializeCore(environment);

    public void SetPresentationVisible(bool value)
    {
        present = value;
        if (controller is not null) controller.IsVisible = value;
    }

    public void SetBackground(Color color)
    {
        background = color;
        if (controller is not null) controller.DefaultBackgroundColor = color;
    }

    private async Task<CoreWebView2> InitializeCore(CoreWebView2Environment environment)
    {
        var parent = await handleReady.Task;
        var created = await CreateController(environment, parent);
        if (handle != parent)
        {
            created.Close();
            throw new OperationCanceledException();
        }
        created.IsVisible = false;
        controller = created;
        if (background is { } color) controller.DefaultBackgroundColor = color;
        Resize();
        controller.IsVisible = present;
        return created.CoreWebView2;
    }

    private async Task<CoreWebView2Controller> CreateController(CoreWebView2Environment environment, nint parent)
    {
        if (background is { } color)
        {
            try
            {
                // Set the first native frame's color before WebView2 draws anything.
                var options = environment.CreateCoreWebView2ControllerOptions();
                options.DefaultBackgroundColor = color;
                return await environment.CreateCoreWebView2ControllerAsync(parent, options);
            }
            catch (NotImplementedException) { } // Older runtimes can still set the color on the controller.
        }
        return await environment.CreateCoreWebView2ControllerAsync(parent);
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        handle = CreateWindowEx(0, "STATIC", "", 0x46000000, 0, 0, 1, 1, parent.Handle, 0, 0, 0);
        if (handle == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        SetWindowSubclass(handle, subclass, 1, 0);
        handleReady.TrySetResult(handle);
        return new PlatformHandle(handle, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        controller?.Close();
        controller = null;
        RemoveWindowSubclass(control.Handle, subclass, 1);
        DestroyWindow(control.Handle);
        handle = 0;
    }

    private nint WindowMessage(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == 0x0005) Resize();
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private void WindowMoved(object? sender, PixelPointEventArgs e) => controller?.NotifyParentWindowPositionChanged();

    private void Resize()
    {
        if (controller is null || !GetClientRect(handle, out var rect)) return;
        controller.Bounds = new System.Drawing.Rectangle(0, 0, Math.Max(1, rect.Right), Math.Max(1, rect.Bottom));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    private delegate nint SubclassProcedure(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(int style, string className, string title, uint flags, int x, int y, int width,
        int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint window, SubclassProcedure callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint window, SubclassProcedure callback, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
}
