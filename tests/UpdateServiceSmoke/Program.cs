using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Classroom.Client;
using Classroom.UpdateService;
using ClassroomSetupPreview;
using static Classroom.Client.StationPackage;

using var publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var trusted = publisher.ExportSubjectPublicKeyInfo();
var payload = AllFiles.ToDictionary(name => name, name => Encoding.UTF8.GetBytes("new " + name));
var release = new StationPackage("1.6.97", "1.0.14",
    payload.ToDictionary(pair => pair.Key, pair => Convert.ToHexString(SHA256.HashData(pair.Value))));
var json = JsonSerializer.SerializeToUtf8Bytes(release);
byte[] signed = [.. publisher.SignData(json, HashAlgorithmName.SHA256), .. json];
var root = Directory.CreateTempSubdirectory("slc-service-test-");
var machine = Directory.CreateDirectory(Path.Combine(root.FullName, "system")).FullName;
var pending = Directory.CreateDirectory(Path.Combine(machine, "pending")).FullName;
var web = Directory.CreateDirectory(Path.Combine(root.FullName, "filter")).FullName;
var filter = Path.Combine(web, Filter);
var service = Path.Combine(machine, ServiceExe);
var oldBuild = new Version(1,6,96);
var stopped = new HashSet<string>();
var failNext = false;
var transaction = new MachineUpdate(machine, web, name => stopped.Add(name), name =>
{
    if (name == Service && failNext) { failNext = false; throw new IOException("test start failure"); }
    stopped.Remove(name);
});
void Stage()
{
    File.WriteAllBytes(Path.Combine(pending, Inventory), signed);
    foreach (var name in MachineFiles) File.WriteAllBytes(Path.Combine(pending, name), payload[name]);
}
void Assert(bool ok, string message)
{
    if (!ok) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}
void Reject(Action action, string message)
{
    try { action(); }
    catch (InvalidDataException) { Console.WriteLine("PASS " + message); return; }
    throw new Exception(message);
}
try
{
    File.WriteAllBytes(Path.Combine(machine,Key), trusted);
    File.WriteAllText(filter,"old web");
    File.WriteAllText(service,"old service");
    Stage();
    using (var identity = WindowsIdentity.GetCurrent())
    using (var timeout = new CancellationTokenSource(12000))
    {
        var testPipe = "slc-test-" + Guid.NewGuid().ToString("N");
        using var pipe = NamedPipeServerStreamAcl.Create(testPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.FirstPipeInstance | PipeOptions.Asynchronous, 65536, 4096, UpdateHost.AccessFor(identity.User!));
        // Query an always-running Windows service for the status only. The test pipe is isolated.
        async Task ExpectFailure(string name, string contains)
        {
            try { await StationServiceHealth.EnsureReady(machine, testPipe, name, 0); }
            catch (InvalidOperationException ex) when (ex.Message.Contains(contains))
            {
                Console.WriteLine($"PASS preflight: {contains}");
                return;
            }
            throw new Exception($"Expected failure: {contains}");
        }
        await ExpectFailure(testPipe, "ไม่พบ SLC LabLink Update Service");
        await ExpectFailure("RpcSs", "อ่านข้อมูลบัญชี");
        var accountFile = Path.Combine(machine, "account.sid");
        File.WriteAllText(accountFile, "S-1-5-7");
        await ExpectFailure("RpcSs", "บัญชี Windows ไม่ตรง");
        File.WriteAllText(accountFile, identity.User!.Value);
        File.WriteAllText(Path.Combine(machine, "transaction"), "test");
        await ExpectFailure("RpcSs", "มีงานค้าง");
        var listening = pipe.WaitForConnectionAsync(timeout.Token);
        var checking = StationServiceHealth.EnsureReady(machine, testPipe, "RpcSs", 3000);
        Assert(!checking.IsCompleted, "preflight waits for the previous transaction");
        File.Delete(Path.Combine(machine, "transaction"));
        await checking;
        Assert(!listening.IsCompleted, "preflight leaves the pipe free for the signed update");
        var client = StationServiceUpdate.Commit(pending, testPipe, machine);
        await listening;
        var staged = Path.Combine(machine, "test-received");
        await UpdateHost.Stage(pipe, staged, trusted, oldBuild, timeout.Token);
        var id = Guid.NewGuid();
        await pipe.WriteAsync(id.ToByteArray(), timeout.Token);
        var ack = new byte[1];
        await pipe.ReadExactlyAsync(ack, timeout.Token);
        File.WriteAllText(Path.Combine(machine, "result"), id.ToString("N") + " ok");
        await client.WaitAsync(timeout.Token);
        Assert(ack[0] == 1 && MachineFiles.All(name => File.ReadAllBytes(Path.Combine(staged, name))
            .SequenceEqual(payload[name])), "local Windows pipe, signed machine file staging and receipt");
    }
    Reject(() => Verify(signed,other.ExportSubjectPublicKeyInfo()), "untrusted publisher rejected");
    var corrupt = signed.ToArray();
    corrupt[^1] ^= 1;
    Reject(() => Verify(corrupt,trusted), "tampered inventory rejected");
    Reject(() => transaction.Commit(new Version(release.Build)), "replay rejected");
    Reject(() => transaction.Commit(new Version(2,0,0)), "downgrade rejected");
    File.AppendAllText(Path.Combine(pending, Filter),"changed");
    Reject(() => transaction.Commit(oldBuild), "changed service rejected before swap");
    Stage();
    failNext = true;
    try { transaction.Commit(oldBuild); throw new Exception("rollback missing"); }
    catch (IOException error) when (error.Message == "test start failure") { }
    Assert(File.ReadAllText(filter) == "old web" && File.ReadAllText(service) == "old service" &&
        stopped.Count == 0, "rollback restores both services and restarts them");
    Stage();
    transaction.Commit(oldBuild);
    Assert(File.ReadAllBytes(filter).SequenceEqual(payload[Filter]) &&
        File.ReadAllBytes(service).SequenceEqual(payload[ServiceExe]) && stopped.Count == 0, "both services updated");

    void ExtractTest(string? corruptName = null, string? extra = null)
    {
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, true))
        {
            foreach (var (name, value) in payload)
            {
                using var file = archive.CreateEntry(ApplicationFiles.Contains(name) ? name : "support/" + name).Open();
                file.Write(value);
                if (name == corruptName) file.WriteByte(12);
            }
            if (extra != null) archive.CreateEntry(extra).Open().Dispose();
            using var signature = archive.CreateEntry("support/" + Inventory).Open();
            signature.Write(signed);
        }
        zip.Position = 0;
        StationServiceUpdate.ExtractVerified(zip, Path.Combine(root.FullName, Guid.NewGuid().ToString("N")),
            new LanRelease("student",release.Build,zip.Length,new string('1',64),release.Display,true),trusted);
    }
    ExtractTest();
    Console.WriteLine("PASS signed full station archive");
    Reject(() => ExtractTest(Supervisor), "corrupt supervisor rejected");
    Reject(() => ExtractTest(ApplicationFiles[1]), "corrupt student application rejected");
    Reject(() => ExtractTest(extra:"../invalid.exe"), "unexpected archive entries rejected");
}
finally { root.Delete(recursive:true); }
