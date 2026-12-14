using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace ClassroomSetupPreview;

internal static partial class Installer
{
    private sealed class EmbeddedApplications : IDisposable
    {
        public sealed record BundledFile(string Path, ZipArchiveEntry[] Parts)
        {
            public long Length => Parts.Sum(part => part.Length);
            public long CompressedLength => Parts.Sum(part => part.CompressedLength);

            public void CopyTo(Stream destination)
            {
                foreach (var part in Parts)
                {
                    using var data = part.Open();
                    data.CopyTo(destination);
                }
            }
        }

        private readonly Dictionary<string, Dictionary<string, string[]>> roles;
        private readonly ZipArchive blobs;

        public EmbeddedApplications()
        {
            using var manifest = Resource("applications.json");
            roles = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string[]>>>(manifest)
                ?? throw new InvalidDataException("ไม่มีข้อมูลโปรแกรมในตัวติดตั้ง");
            var source = Resource("applications.zip");
            try { blobs = new ZipArchive(source, ZipArchiveMode.Read); }
            catch { source.Dispose(); throw; }
        }

        public BundledFile[] Files(string role)
        {
            if (!roles.TryGetValue(role, out var map) || map.Count is < 1 or > 3000)
                throw new InvalidDataException("ชุดโปรแกรมมีจำนวนไฟล์ผิดปกติ");
            var files = map.Select(file =>
            {
                if (file.Value is not { Length: > 0 and <= 25000 })
                    throw new InvalidDataException($"ข้อมูลไฟล์ {file.Key} ไม่ถูกต้อง");
                var parts = file.Value.Select(id => blobs.GetEntry(id)
                    ?? throw new InvalidDataException($"ชุดโปรแกรมขาดส่วนของไฟล์ {file.Key}"));
                return new BundledFile(file.Key, parts.ToArray());
            }).ToArray();
            if (files.Sum(file => file.Length) > 1_250_000_000)
                throw new InvalidDataException("ชุดโปรแกรมมีขนาดผิดปกติ");
            return files;
        }

        public void ExtractRole(string role, string destination, Action<double>? copied = null)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)) + Path.DirectorySeparatorChar;
            var files = Files(role);
            long total = files.Sum(file => file.Length);
            long complete = 0;
            foreach (var part in files)
            {
                var file = Path.GetFullPath(part.Path, root);
                if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("ตำแหน่งไฟล์ออกนอกโฟลเดอร์ติดตั้ง");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                using (var output = File.Open(file, FileMode.CreateNew, FileAccess.Write))
                    part.CopyTo(output);
                complete += part.Length;
                if (total > 0) copied?.Invoke((double)complete / total);
            }
        }

        private BundledFile[] StationSupport() =>
            [SupportTool(GuardBundlePath), SupportTool(FirewallBundlePath), SupportTool(UpdateServiceBundlePath)];

        public byte[] SupportBytes(string path)
        {
            using var bytes = new MemoryStream();
            SupportTool(path).CopyTo(bytes);
            return bytes.ToArray();
        }

        public void VerifyStation()
        {
            var signed = Classroom.Client.StationPackage.Verify(SupportBytes(SignatureBundlePath), SupportBytes(PublicKeyBundlePath));
            if (signed.Build != BundleBuildVersion.ToString(3) || signed.Display != BundleVersion)
                throw new InvalidDataException("รุ่นที่ลงลายเซ็นไม่ตรงกับตัวติดตั้ง");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in Files("student").Concat(StationSupport()))
            {
                var name = Path.GetFileName(file.Path);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[128 * 1024];
                foreach (var part in file.Parts)
                {
                    using var source = part.Open();
                    int read;
                    while ((read = source.Read(buffer)) > 0) hash.AppendData(buffer, 0, read);
                }
                if (!seen.Add(name) || !signed.Files.TryGetValue(name, out var digest) ||
                    !Convert.ToHexString(hash.GetHashAndReset()).Equals(digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("ลายเซ็นไม่ตรงกับไฟล์ " + name);
            }
            if (seen.Count != signed.Files.Count) throw new InvalidDataException("ส่วนประกอบเครื่องผู้ใช้ไม่ครบ");
        }

        public void WriteLanRelease(string role, string path)
        {
            using var target = ZipFile.Open(path, ZipArchiveMode.Create);
            var payload = Files(role).AsEnumerable();
            if (role == "student")
            {
                VerifyStation();
                payload = payload.Concat(StationSupport()).Append(SupportTool(SignatureBundlePath));
            }
            foreach (var file in payload)
            {
                var relative = role == "student" && file.Path.Contains('/') ? "support/" + Path.GetFileName(file.Path) : file.Path;
                var entry = target.CreateEntry(relative, CompressionLevel.Fastest);
                entry.LastWriteTime = file.Parts[0].LastWriteTime;
                using var output = entry.Open();
                file.CopyTo(output);
            }
        }

        public BundledFile SupportTool(string path) => Files("support").FirstOrDefault(file => file.Path == path)
            ?? throw new InvalidDataException($"ชุดติดตั้งขาด {path}");

        public void VerifyHashes()
        {
            foreach (var blob in blobs.Entries)
            {
                using var contents = blob.Open();
                if (Convert.ToHexString(SHA256.HashData(contents)) != blob.FullName)
                    throw new InvalidDataException($"ข้อมูลในชุดติดตั้งเสียหาย ({blob.FullName})");
            }
        }

        public void Dispose() => blobs.Dispose();
    }
}
