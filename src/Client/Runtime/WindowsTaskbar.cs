using System.Runtime.InteropServices;

namespace Classroom.Client;

public static class WindowsTaskbar
{
    private static readonly Guid AppKeys = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private static readonly Lazy<(nint Large, nint Small)> AppIcons = new(() =>
    {
        if (Environment.ProcessPath is not { } path) return default;
        ExtractIconExW(path, 0, out var large, out var small, 1);
        if (large == 0 && small == 0) return default;
        // Windows keeps these handles for as long as any caption can use them.
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (large != 0) DestroyIcon(large);
            if (small != 0 && small != large) DestroyIcon(small);
        };
        return (large, small);
    });

    public static void Initialize(string role)
    {
        if (OperatingSystem.IsWindows()) SetCurrentProcessExplicitAppUserModelID($"SLCLabLink.{role}");
    }

    public static void SetWindow(nint handle, string role, string name, string? configuration = null)
    {
        if (!OperatingSystem.IsWindows() || handle == 0 || Environment.ProcessPath is not { } executable) return;
        RestoreTitleIcon(handle);
        var interfaceId = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(handle, ref interfaceId, out var store) < 0) return;
        try
        {
            string command = Quote(executable);
            if (!string.IsNullOrEmpty(configuration)) command += " " + Quote(configuration);
            Set(2, command);
            Set(3, executable + ",0");
            Set(4, name);
            Set(5, $"SLCLabLink.{role}");
            store.Commit();
        }
        finally { Marshal.ReleaseComObject(store); }

        void Set(uint number, string text)
        {
            var key = new PropertyKey(AppKeys, number);
            var value = new PropVariant { Type = 31, Value = Marshal.StringToCoTaskMemUni(text) };
            try { store.SetValue(ref key, ref value); }
            finally { PropVariantClear(ref value); }
        }
    }

    public static void RestoreTitleIcon(nint handle)
    {
        if (!OperatingSystem.IsWindows() || handle == 0) return;
        var (large, small) = AppIcons.Value;
        const uint setIcon = 0x0080;
        if (small != 0) SendMessageW(handle, setIcon, 0, small);
        if (large != 0) SendMessageW(handle, setIcon, 1, large);
    }

    private static string Quote(string path) => "\"" + path + "\"";

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private readonly struct PropertyKey(Guid id, uint index)
    {
        private readonly Guid format = id;
        private readonly uint property = index;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Value;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string id);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconExW(string file, int index, out nint large, out nint small, uint count);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint window, uint message, nuint wParam, nint lParam);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(nint window, ref Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}
