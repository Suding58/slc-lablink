using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace ClassroomSetupPreview;

internal static class WindowsShortcut
{
    private static readonly Guid ShellLinkClass = new("00021401-0000-0000-C000-000000000046");

    internal static string ReadTarget(string path)
    {
        var link = Open();
        try
        {
            ((IPersistFile)link).Load(path, 0);
            var target = new StringBuilder(260);
            const uint rawPath = 4;
            link.GetPath(target, target.Capacity, IntPtr.Zero, rawPath);
            return target.ToString();
        }
        finally { Marshal.ReleaseComObject(link); }
    }

    internal static void Save(string path, string target, string? configuration, string description)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var staged = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".lnk");
        var link = Open();
        try
        {
            link.SetPath(target);
            if (configuration is not null) link.SetArguments("\"" + configuration + "\"");
            link.SetWorkingDirectory(Path.GetDirectoryName(target)!);
            link.SetDescription(description);
            ((IPersistFile)link).Save(staged, false);
            File.Move(staged, path, overwrite: true);
        }
        finally
        {
            Marshal.ReleaseComObject(link);
            if (File.Exists(staged)) File.Delete(staged);
        }
    }

    private static IShellLinkW Open()
    {
        var type = Type.GetTypeFromCLSID(ShellLinkClass, throwOnError: true)!;
        return (IShellLinkW)Activator.CreateInstance(type)!;
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        // Unused methods preserve the order of the native vtable.
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int capacity, IntPtr findData, uint flags);
        void GetIDList();
        void SetIDList();
        void GetDescription();
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
        void GetWorkingDirectory();
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments();
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey();
        void SetHotkey();
        void GetShowCmd();
        void SetShowCmd();
        void GetIconLocation();
        void SetIconLocation();
        void SetRelativePath();
        void Resolve();
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
