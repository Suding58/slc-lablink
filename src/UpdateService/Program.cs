using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using Classroom.Client;
using Microsoft.Win32;
using static Classroom.Client.StationPackage;

namespace Classroom.UpdateService;

internal sealed class UpdateHost : ServiceBase
{
    private readonly CancellationTokenSource lifetime = new();
    private static readonly string Pending = Path.Combine(Root, "pending");
    private static readonly string Busy = Path.Combine(Root, "transaction");
    private static readonly string Helper = Path.Combine(Root, "Apply.exe");
    private static readonly Version Current = new(typeof(UpdateHost).Assembly.GetName().Version!.ToString(3));
    private static readonly RuntimeJournal Journal = new("Student", "update-service");

    private static int Main(string[] args)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!identity.IsSystem || Environment.UserInteractive) return 2;
        if (args is ["--commit"] && At(Helper)) return Commit();
        if (args.Length != 0 || !At(Path.Combine(Root, ServiceExe))) return 2;
        using var service = new UpdateHost { ServiceName = Service };
        Run(service);
        return 0;
    }

    private static bool At(string path) =>
        string.Equals(Environment.ProcessPath, path, StringComparison.OrdinalIgnoreCase);

    protected override void OnStart(string[] args)
    {
        var account = new SecurityIdentifier(File.ReadAllText(Path.Combine(Root, "account.sid")).Trim());
        _ = Serve(AccessFor(account), lifetime.Token);
    }

    internal static PipeSecurity AccessFor(SecurityIdentifier account)
    {
        var acl = new PipeSecurity();
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new(account, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return acl;
    }

    protected override void OnStop() => lifetime.Cancel();

    private static async Task Serve(PipeSecurity acl, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = NamedPipeServerStreamAcl.Create(Pipe, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 65536, 4096, acl);
                await pipe.WaitForConnectionAsync(stop);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                await Receive(pipe, timeout.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                Journal.Write("service_update_rejected", error: error);
                await Task.Delay(500, stop);
            }
        }
    }

    internal static async Task Stage(Stream input, string directory, byte[] publicKey, Version current, CancellationToken stop)
    {
        var length = new byte[4];
        await input.ReadExactlyAsync(length, stop);
        var size = BinaryPrimitives.ReadInt32LittleEndian(length);
        if (size is <= 64 or > MaxInventory) throw new InvalidDataException();
        var signed = new byte[size];
        await input.ReadExactlyAsync(signed, stop);
        var package = Verify(signed, publicKey);
        if (Version.Parse(package.Build) <= current) throw new InvalidDataException("Stale update");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, Inventory), signed);
        var buffer = new byte[128 * 1024];
        foreach (var name in MachineFiles)
        {
            await input.ReadExactlyAsync(length, stop);
            long remaining = BinaryPrimitives.ReadInt32LittleEndian(length);
            if (remaining is <= 0 or > MaxComponent) throw new InvalidDataException();
            using var file = File.Create(Path.Combine(directory, name));
            while (remaining > 0)
            {
                int count = (int)Math.Min(remaining, buffer.Length);
                await input.ReadExactlyAsync(buffer.AsMemory(0, count), stop);
                await file.WriteAsync(buffer.AsMemory(0, count), stop);
                remaining -= count;
            }
            file.Position = 0;
            package.CheckFile(name, file);
        }

    }

    private static async Task Receive(Stream input, CancellationToken stop)
    {
        if (File.Exists(Busy)) throw new IOException("Unfinished update");
        await Stage(input, Pending, File.ReadAllBytes(Path.Combine(Root, Key)), Current, stop);
        // The helper is a copy of our already installed binary, never an
        // executable from the request. It can stop and replace the host itself.
        File.Copy(Environment.ProcessPath!, Helper, true);
        var id = Guid.NewGuid();
        File.WriteAllText(Busy, id.ToString("N"));
        try
        {
            await input.WriteAsync(id.ToByteArray(), stop);
            var ack = new byte[1];
            await input.ReadExactlyAsync(ack, stop);
            if (ack[0] != 1) throw new InvalidDataException();
            using var process = Process.Start(new ProcessStartInfo(Helper, "--commit")
                { UseShellExecute = false, WorkingDirectory = Root, CreateNoWindow = true })
                ?? throw new IOException("Unable to start local maintenance");
        }
        catch { File.Delete(Busy); throw; }
    }

    private static int Commit()
    {
        var id = Guid.ParseExact(File.ReadAllText(Busy), "N");
        var result = "failed";
        try
        {
            CheckService(Service, Path.Combine(Root, ServiceExe));
            CheckService(FilterService, Path.Combine(FilterRoot, Filter));
            new MachineUpdate(Root, FilterRoot, StopComponent, StartComponent).Commit(Current);
            result = "ok";
        }
        catch (Exception error)
        {
            if (error is AggregateException) result = "repair";
            Journal.Write("service_update_failed", error: error, reason: result);
        }
        File.WriteAllText(Path.Combine(Root, "result.tmp"), id.ToString("N") + " " + result);
        File.Move(Path.Combine(Root, "result.tmp"), Path.Combine(Root, "result"), true);
        File.Delete(Busy);
        return result == "ok" ? 0 : 1;
    }

    private static void CheckService(string name, string path)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
        if (!string.Equals(key?.GetValue("ImagePath")?.ToString()?.Trim('"'), path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unknown service registration");
    }

    private static void StopComponent(string name)
    {
        using var service = new ServiceController(name);
        if (service.Status == ServiceControllerStatus.Stopped) return;
        if (service.Status != ServiceControllerStatus.StopPending) service.Stop(stopDependentServices: false);
        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(12));
    }

    private static void StartComponent(string name)
    {
        using var service = new ServiceController(name);
        if (service.Status != ServiceControllerStatus.Running) service.Start();
        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(12));
        Thread.Sleep(1500);
        service.Refresh();
        if (service.Status != ServiceControllerStatus.Running) throw new IOException("Service exited during startup");
    }
}
