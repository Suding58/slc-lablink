using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Classroom.Client;

namespace Classroom.Student;

internal static class PackagedPrograms
{
    private static readonly Guid ActivationClass = new("45ba127d-10a8-46ea-8ab7-56ea9078943c");
    private static readonly string[] AdministrativePackages =
    [
        "WindowsTerminal", "PowerShell", "WindowsSubsystemForLinux", "DesktopAppInstaller",
        "SecHealthUI", "WindowsStore", "WindowsAppRuntime", "ImmersiveControlPanel"
    ];

    public static ManagedProgram[] Discover()
    {
        var available = new List<ManagedProgram>();
        object? shell = null, folder = null, items = null;
        try
        {
            if (Type.GetTypeFromProgID("Shell.Application") is not { } type) return [];
            shell = Activator.CreateInstance(type);
            folder = ((dynamic)shell!).NameSpace("shell:AppsFolder");
            if (folder is null) return [];
            items = ((dynamic)folder).Items();
            int count = (int)((dynamic)items).Count;
            for (var index = 0; index < count && available.Count < 100; index++)
            {
                object? item = null;
                try
                {
                    item = ((dynamic)items).Item(index);
                    if (item is null) continue;
                    string? identity = ((dynamic)item).ExtendedProperty("System.AppUserModel.ID") as string;
                    string? name = ((dynamic)item).Name as string;
                    if (!ValidIdentity(identity) || name is not { Length: > 0 and <= 150 } || name.Any(char.IsControl)) continue;
                    var id = "app.store." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity!.ToUpperInvariant()))[..16]);
                    available.Add(new(id, name, identity, StoreApp: true));
                }
                catch (COMException) { }
                finally { Release(item); }
            }
        }
        catch (Exception error) when (error is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
        finally
        {
            Release(items);
            Release(folder);
            Release(shell);
        }
        return available.ToArray();
    }

    public static void Open(string appUserModelId)
    {
        if (!ValidIdentity(appUserModelId)) throw new InvalidOperationException("แอป Microsoft Store นี้ใช้เปิดไม่ได้");
        var type = Type.GetTypeFromCLSID(ActivationClass, throwOnError: true)!;
        var launcher = (IApplicationActivationManager)Activator.CreateInstance(type)!;
        try { Marshal.ThrowExceptionForHR(launcher.ActivateApplication(appUserModelId, null, 0, out _)); }
        catch (COMException) { throw new InvalidOperationException("Windows เปิดแอป Microsoft Store นี้ไม่ได้"); }
        finally { Release(launcher); }
    }

    private static bool ValidIdentity(string? value)
    {
        if (value is not { Length: > 16 and <= 150 }) return false;
        var bang = value.IndexOf('!');
        if (bang <= 14 || bang == value.Length - 1 || value[bang - 14] != '_') return false;
        if (value.Where((_, index) => index != bang).Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            return false;
        return !AdministrativePackages.Any(name => value[..bang].Contains(name, StringComparison.OrdinalIgnoreCase));
    }

    private static void Release(object? item)
    {
        if (item is not null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
    }

    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments, uint options, out uint processId);
    }
}
