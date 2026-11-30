using System.Reflection;

namespace Classroom.Client;

public static class ProductIdentity
{
    public const string Name = "SLC LabLink";
    public const string FullName = "ระบบจัดการห้องคอมพิวเตอร์";
    public const string Developer = "SAMSUDIN MAMA";
    public const string DeveloperGitHub = "https://github.com/Suding58";
    public const string Setup = Name + " Setup";
    public const string Teacher = Name + " Teacher";
    public const string Student = Name + " Student";
    public const string StationUpdater = Name + " Update";
    public const string AdministratorRole = "ผู้ดูแล";
    public const string UserRole = "ผู้ใช้";
    public const string TeacherDisplayName = Name + " · " + AdministratorRole;
    public const string StudentDisplayName = Name + " · " + UserRole;
    public const string Server = Name + " Server";
    public const string Supervisor = Name + " Student Supervisor";
    public const string BrowserHost = Name + " Browser Host";

    public static string DisplayVersion(Assembly assembly) =>
        Version.TryParse(assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version, out var version) && version.Build >= 0
            ? version.ToString(3) : assembly.GetName().Version!.ToString(3);

    public static string WindowTitle(string area, Assembly assembly) => $"{Name} | {area} | v{DisplayVersion(assembly)}";
    public static string WindowTitle(Assembly assembly) => $"{Name} | v{DisplayVersion(assembly)}";

    public static string Executable(string directory, string displayName, string legacy)
    {
        var current = Path.Combine(directory, displayName + ".exe");
        return File.Exists(current) ? current : Path.Combine(directory, legacy + ".exe");
    }
}
