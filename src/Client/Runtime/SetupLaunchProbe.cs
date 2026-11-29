using System.Security.Cryptography;
using System.Text;

namespace Classroom.Client;

public sealed class SetupLaunchProbe(string resultPath)
{
    public static SetupLaunchProbe? Parse(string[] arguments)
        => arguments is [_, "--setup-probe", var path] ? new SetupLaunchProbe(path) : null;

    public void Ready() => Report("ready");
    public void Failed(Exception error) => Report("failed: " + error.Message);
    public string BrowserFolder => BrowserFolderFor(resultPath);

    public static string BrowserFolderFor(string path)
    {
        var identifier = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        return Path.Combine(Path.GetTempPath(), "ClassroomTeacherProbe-" + identifier);
    }

    private void Report(string message)
    {
        var temporary = resultPath + ".tmp";
        File.WriteAllText(temporary, message);
        File.Move(temporary, resultPath, true);
    }
}
