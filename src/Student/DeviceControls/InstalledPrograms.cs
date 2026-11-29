using System.Diagnostics;
using Microsoft.Win32;
using Classroom.Client;

namespace Classroom.Student;

internal sealed class InstalledPrograms
{
    private sealed record LocalProgram(ManagedProgram Item, string ProcessName, bool BuiltIn);
    private static readonly string[] ProgramRoots =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
    ];
    private static readonly HashSet<string> CommandHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "bash", "wsl", "wscript", "cscript", "mshta", "rundll32", "regsvr32",
        "msiexec", "mmc", "regedit", "taskmgr", "schtasks"
    };
    private Dictionary<string, LocalProgram>? items;

    public ManagedProgram[] Refresh()
    {
        items = Discover();
        return items.Values.Select(program => program.Item).OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(150).ToArray();
    }

    public void Open(string? id, AccessSettings settings)
    {
        items ??= Discover();
        if (!AccessSettings.ValidApp(id) || !items.TryGetValue(id!, out var program))
            throw new InvalidOperationException("ไม่พบโปรแกรมนี้ในรายการของเครื่อง");
        if (program.Item.StoreApp)
        {
            if (settings.Apps != AccessMode.Open)
                throw new InvalidOperationException("เครื่องนี้กำลังใช้กฎแอป จึงเปิดแอป Microsoft Store จากรายการด่วนไม่ได้");
            PackagedPrograms.Open(program.Item.Path);
            return;
        }
        if (!SafeExecutable(program.Item.Path, program.BuiltIn))
            throw new InvalidOperationException("ไม่พบโปรแกรมนี้ในรายการของเครื่อง");
        if (!settings.AllowsApp(program.ProcessName))
            throw new InvalidOperationException("แอปนี้ถูกจำกัดตามกฎแอปของเครื่อง");
        using var started = Process.Start(new ProcessStartInfo(program.Item.Path)
        {
            UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(program.Item.Path)!
        });
    }

    public static bool IsProgramFolder(string path) => ProgramRoots.Any(root => StudentFiles.IsWithin(path, root));

    private static Dictionary<string, LocalProgram> Discover()
    {
        var result = new Dictionary<string, LocalProgram>(StringComparer.OrdinalIgnoreCase);
        var system = Environment.SystemDirectory;
        Add("notepad", "Notepad", "notepad", true, [Path.Combine(system, "notepad.exe")]);
        Add("paint", "Paint", "mspaint", true, [Path.Combine(system, "mspaint.exe")]);
        Add("calculator", "Calculator", "CalculatorApp", true, [Path.Combine(system, "calc.exe")]);
        Add("word", "Microsoft Word", "WINWORD", false, Office("WINWORD.EXE"));
        Add("excel", "Microsoft Excel", "EXCEL", false, Office("EXCEL.EXE"));
        Add("powerpoint", "Microsoft PowerPoint", "POWERPNT", false, Office("POWERPNT.EXE"));

        var executables = result.Values.Select(item => item.Item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var paths = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
                if (paths is null) continue;
                foreach (var entry in paths.GetSubKeyNames())
                {
                    if (result.Count >= 120) break;
                    using var key = paths.OpenSubKey(entry);
                    if (key?.GetValue(null) is not string registered) continue;
                    var path = registered.Trim().Trim('"');
                    if (!string.Equals(Path.GetFileName(path), entry, StringComparison.OrdinalIgnoreCase) ||
                        !SafeExecutable(path, false) || !executables.Add(path)) continue;
                    var name = Path.GetFileNameWithoutExtension(path);
                    var id = "app." + name.ToLowerInvariant();
                    if (!AccessSettings.ValidApp(id)) continue;
                    var label = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
                    if (label is not { Length: > 0 and <= 150 } || label.Any(char.IsControl)) label = name;
                    Add(id, label, name, false, [path]);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or
                System.ComponentModel.Win32Exception or ArgumentException) { }
        }
        foreach (var program in PackagedPrograms.Discover().Take(150 - result.Count))
            result.TryAdd(program.Id, new LocalProgram(program, "", false));
        return result;

        void Add(string id, string label, string name, bool builtIn, IEnumerable<string> paths)
        {
            var path = paths.FirstOrDefault(item => SafeExecutable(item, builtIn));
            if (path is not null) result.TryAdd(id, new LocalProgram(new ManagedProgram(id, label, path, ProcessName: name), name, builtIn));
        }
    }

    private static IEnumerable<string> Office(string exe) => ProgramRoots.Where(root => !string.IsNullOrEmpty(root))
        .SelectMany(root => new[] { Path.Combine("root", "Office16"), "Office16" }
            .Select(folder => Path.Combine(root, "Microsoft Office", folder, exe)));

    private static bool SafeExecutable(string path, bool builtIn)
    {
        if (path.Length > 400 || !Path.IsPathFullyQualified(path) || Path.GetPathRoot(path) is not { Length: 3 } ||
            !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) ||
            CommandHosts.Contains(Path.GetFileNameWithoutExtension(path))) return false;
        try
        {
            var fullPath = Path.GetFullPath(path);
            if (!(builtIn ? StudentFiles.IsWithin(fullPath, Environment.SystemDirectory) : IsProgramFolder(fullPath)) ||
                !string.Equals(fullPath, path, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath) ||
                (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0) return false;
            for (var parent = new FileInfo(fullPath).Directory; parent is not null; parent = parent.Parent)
                if ((File.GetAttributes(parent.FullName) & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
