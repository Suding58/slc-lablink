using System.Security.Cryptography;
using System.Text.Json;

namespace Classroom.Client;

// The signing key never travels with a release. Setup pins the publisher's
// public key once in Program Files. The signed inventory binds names to hashes.
public sealed record StationPackage(string Build, string Display, Dictionary<string, string> Files)
{
    public const string Service = "SLCLabLinkUpdate";
    public const string ServiceExe = "SLC LabLink Update Service.exe";
    public const string Pipe = "SLC.LabLink.Update.v1";
    public const string Filter = "SLC LabLink Web Filter.exe";
    public const string FilterService = "SLCLabLinkFirewall";
    public const string Supervisor = "SLC LabLink Student Supervisor.exe";
    public const string Inventory = "station.signed";
    public const string Key = "publisher.key";
    public const int MaxInventory = 16384;
    public const long MaxComponent = 160L * 1024 * 1024;
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "SLC LabLink Update Service");
    public static string FilterRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "SLC LabLink Firewall");
    public static readonly string[] ApplicationFiles =
        ["Classroom.Student.dll", "SLC LabLink Student.exe", "SLC LabLink Update.exe", "ffmpeg.exe", "FFmpeg-LICENSE.txt"];
    public static readonly string[] MachineFiles = [Filter, ServiceExe];
    public static readonly string[] AllFiles = [..ApplicationFiles, Supervisor, ..MachineFiles];

    public static StationPackage Verify(byte[] signed, byte[] publicKey)
    {
        if (signed.Length is <= 64 or > MaxInventory) throw new InvalidDataException("ข้อมูลลายเซ็นไม่ครบ");
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(publicKey, out var used);
        if (used != publicKey.Length || key.KeySize != 256 ||
            !key.VerifyData(signed.AsSpan(64), signed.AsSpan(0, 64), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("ตรวจสอบลายเซ็นผู้เผยแพร่ชุดอัปเดตไม่ผ่าน");
        var release = JsonSerializer.Deserialize<StationPackage>(signed.AsSpan(64));
        if (release is null || !LanRelease.IsThreePartVersion(release.Build) ||
            !LanRelease.IsThreePartVersion(release.Display) || release.Files?.Count != AllFiles.Length ||
            AllFiles.Any(name => !release.Files.TryGetValue(name, out var hash) ||
                hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit)))
            throw new InvalidDataException("รายการส่วนประกอบของชุดอัปเดตไม่ถูกต้อง");
        return release;
    }

    public void CheckFile(string name, Stream contents)
    {
        if (!Files.TryGetValue(name, out var expected) ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(contents), Convert.FromHexString(expected)))
            throw new InvalidDataException("ตรวจสอบไฟล์อัปเดตไม่ผ่าน · " + name);
    }

    public static byte[] ReadInventory(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is <= 64 or > MaxInventory) throw new InvalidDataException("ขนาดข้อมูลลายเซ็นผิดปกติ");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }
}
