using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Principal;
using Classroom.Client;
using static Classroom.Client.StationPackage;

namespace ClassroomSetupPreview;

internal static class StationServiceUpdate
{
    internal const string Support = "support";

    internal static void ExtractVerified(Stream zip, string staging, LanRelease release, byte[] trustedKey)
    {
        using var contents = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        var names = ApplicationFiles.Concat(new[] { Supervisor, Filter, ServiceExe, Inventory }
            .Select(name => Support + "/" + name)).ToHashSet(StringComparer.Ordinal);
        if (contents.Entries.Count != names.Count ||
            contents.Entries.Any(entry => !names.Remove(entry.FullName) || entry.Length is <= 0 or > MaxComponent))
            throw new InvalidDataException("ไฟล์ในชุดอัปเดตไม่ตรงตามรายการเครื่องผู้ใช้");
        var signature = contents.GetEntry(Support + "/" + Inventory)!;
        if (signature.Length > MaxInventory) throw new InvalidDataException("ข้อมูลลายเซ็นใหญ่เกินกำหนด");
        var bytes = new byte[signature.Length];
        using (var stream = signature.Open()) stream.ReadExactly(bytes);
        var package = Verify(bytes, trustedKey);
        if (package.Build != release.Version || package.Display != release.PublicVersion)
            throw new InvalidDataException("รุ่นที่ลงลายเซ็นไม่ตรงกับรุ่นที่สั่ง");
        Directory.CreateDirectory(Path.Combine(staging, Support));
        foreach (var entry in contents.Entries)
        {
            var target = Path.Combine(staging, entry.FullName);
            using var output = File.Open(target, FileMode.CreateNew, FileAccess.ReadWrite);
            using (var source = entry.Open()) source.CopyTo(output);
            output.Position = 0;
            if (entry != signature) package.CheckFile(entry.Name, output);
        }
    }

    internal static Task Commit(string folder) => Commit(folder, Pipe, Root);

    internal static async Task Commit(string folder, string pipeName, string resultDirectory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(175));
        var token = timeout.Token;
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeAccessRights.ReadWrite, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        try { await pipe.ConnectAsync(15000, token).ConfigureAwait(false); }
        catch (UnauthorizedAccessException error)
        {
            throw new InvalidOperationException("Windows ปฏิเสธสิทธิ์ติดต่อ Update Service · ตรวจบัญชี Windows ที่ติดตั้ง (รหัส 5)", error);
        }
        catch (TimeoutException error)
        {
            throw new InvalidOperationException("Update Service ไม่ตอบรับภายใน 15 วินาที · ตรวจสถานะบริการและงานอัปเดตในเซสชันอื่น", error);
        }

        async Task SendFile(string name)
        {
            using var input = File.OpenRead(Path.Combine(folder, name));
            if (input.Length is <= 0 or > MaxComponent) throw new InvalidDataException("ขนาดไฟล์อัปเดตไม่ถูกต้อง");
            var size = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(size, checked((int)input.Length));
            await pipe.WriteAsync(size, token).ConfigureAwait(false);
            await input.CopyToAsync(pipe, token).ConfigureAwait(false);
        }
        await SendFile(Inventory).ConfigureAwait(false);
        foreach (var name in MachineFiles) await SendFile(name).ConfigureAwait(false);
        var id = new byte[16];
        await pipe.ReadExactlyAsync(id, token).ConfigureAwait(false);
        var prefix = new Guid(id).ToString("N") + " ";
        await pipe.WriteAsync(new byte[] { 1 }, token).ConfigureAwait(false);
        // Release the old server's pipe instance before restarting the service.
        pipe.Close();
        var path = Path.Combine(resultDirectory, "result");
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(300, token).ConfigureAwait(false);
            string response;
            try { response = await File.ReadAllTextAsync(path, token).ConfigureAwait(false); }
            catch (IOException) { continue; }
            if (!response.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (response == prefix + "ok") return;
            throw new InvalidOperationException(response == prefix + "repair"
                ? "คืนบริการ Windows ไม่ครบ กรุณาซ่อมแซมผู้ใช้" : "อัปเดตบริการ Windows ไม่สำเร็จ ตรวจบันทึก Update Service");
        }
        throw new TimeoutException("บริการอัปเดตไม่ตอบกลับ");
    }
}
