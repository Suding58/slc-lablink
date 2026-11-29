using System.Runtime.InteropServices;
using Classroom.Client;

namespace Classroom.Student;

internal sealed class StudentFiles(string inbox)
{
    private static readonly Guid Downloads = new("374DE290-123F-4565-9164-39C4925E467B");

    public DeliveryFolder[] Available() => Enum.GetValues<DeliveryRoot>()
        .Select(root => (root, path: Folder(root)))
        .Where(item => item.path is { Length: > 0 and <= 400 })
        .Select(item => new DeliveryFolder(item.root, item.path!)).ToArray();

    public string Resolve(FileDestination target)
    {
        var parts = target.Parts() ?? throw new InvalidOperationException("โฟลเดอร์ย่อยไม่ถูกต้อง");
        var folder = Folder(target.Root) ?? throw new InvalidOperationException("ไม่พบโฟลเดอร์ปลายทางของ Windows");
        var path = Path.GetFullPath(parts.Aggregate(folder, Path.Combine));
        if (!AcceptsFiles(path, target.Root))
            throw new InvalidOperationException("ไม่สามารถบันทึกไฟล์ลงโฟลเดอร์นี้");
        EnsureLocalFolders(path);
        return path;
    }

    private string? Folder(DeliveryRoot root)
    {
        var path = root switch
        {
            DeliveryRoot.Inbox => inbox,
            DeliveryRoot.Desktop => UserFolder(Environment.SpecialFolder.DesktopDirectory),
            DeliveryRoot.Documents => UserFolder(Environment.SpecialFolder.MyDocuments),
            DeliveryRoot.Downloads => KnownDownloads(),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || Path.GetPathRoot(path) is not { Length: 3 })
            return null;
        var resolved = Path.GetFullPath(path);
        return AcceptsFiles(resolved, root) ? resolved : null;
    }

    private static bool AcceptsFiles(string path, DeliveryRoot root) =>
        !string.Equals(path, Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase) &&
        !InstalledPrograms.IsProgramFolder(path) &&
        !IsWithin(path, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) &&
        !IsWithin(path, Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)) &&
        (root == DeliveryRoot.Inbox ||
            (!IsWithin(path, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)) &&
             !IsWithin(path, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))));

    internal static bool IsWithin(string path, string root)
    {
        if (string.IsNullOrEmpty(root)) return false;
        root = Path.TrimEndingDirectorySeparator(root);
        return path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureLocalFolders(string path)
    {
        var ancestors = new Stack<DirectoryInfo>();
        for (var folder = new DirectoryInfo(path); folder is not null; folder = folder.Parent) ancestors.Push(folder);
        while (ancestors.TryPop(out var folder))
        {
            if (!folder.Exists) folder.Create();
            var attributes = File.GetAttributes(folder.FullName);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                throw new InvalidOperationException("ปลายทางต้องเป็นโฟลเดอร์ในเครื่องที่ไม่มีลิงก์เปลี่ยนเส้นทาง");
        }
    }

    private static string UserFolder(Environment.SpecialFolder folder) =>
        Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

    private static string? KnownDownloads()
    {
        var id = Downloads;
        const uint doNotVerify = 0x4000;
        var result = SHGetKnownFolderPath(in id, doNotVerify, 0, out var path);
        try { return result >= 0 ? Marshal.PtrToStringUni(path) : null; }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, nint token, out nint path);
}
