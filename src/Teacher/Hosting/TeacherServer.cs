using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Classroom.Client;

namespace Classroom.Teacher;

internal sealed class TeacherServer : IDisposable
{
    private readonly List<HostedProcess> children = [];

    public static bool DynamicLan(AgentConfig config) =>
        config.LocalHost is not null && config.CertificateSha256 is { } pin && TlsPin.Valid(pin) &&
        new Uri(config.Origin).Scheme == "https";

    public static ClassroomApi CreateApi(AgentConfig config)
    {
        var origin = new Uri(config.Origin);
        if (DynamicLan(config)) origin = new UriBuilder(origin) { Host = "127.0.0.1" }.Uri;
        return new ClassroomApi(origin.AbsoluteUri, config.CertificateSha256);
    }

    public async Task Start(ClassroomApi api, LocalHostConfig config, CancellationToken stop, bool dynamicLan = false)
    {
        var directory = Path.GetDirectoryName(config.ServerExecutable)!;
        var brandedServer = Path.Combine(directory, ProductIdentity.Server + ".exe");
        if (File.Exists(brandedServer)) config = config with { ServerExecutable = brandedServer };
        if (await IsReady(api, stop)) return;
        stop.ThrowIfCancellationRequested();
        if (!IPAddress.TryParse(api.Origin.Host, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.Equals(IPAddress.Any))
            throw new InvalidDataException("ระบุ IPv4 ของเครื่องผู้ดูแลสำหรับเซิร์ฟเวอร์ห้องทดสอบ");
        foreach (var file in new[] { config.ServerExecutable, config.ServerConfig, config.CertificatePasswordFile,
            config.MediaExecutable, config.MediaConfig })
            if (!File.Exists(file)) throw new FileNotFoundException("ไฟล์เซิร์ฟเวอร์ของเครื่องผู้ดูแลหาย", file);

        try
        {
            children.Add(new HostedProcess("MediaMTX", config.MediaExecutable, [config.MediaConfig],
                new Dictionary<string, string>
                {
                    ["MTX_WEBRTCADDITIONALHOSTS"] = dynamicLan ? "127.0.0.1" : address.ToString(),
                    ["MTX_WEBRTCLOCALUDPADDRESS"] = dynamicLan ? "0.0.0.0:8189" : $"{address}:8189",
                    ["MTX_WEBRTCIPSFROMINTERFACES"] = dynamicLan ? "yes" : "no"
                }));
            children.Add(new HostedProcess("Classroom Server", config.ServerExecutable, [],
                new Dictionary<string, string>
                {
                    ["CLASSROOM_CONFIG"] = config.ServerConfig,
                    ["CLASSROOM_CERT_PASSWORD"] = File.ReadAllText(config.CertificatePasswordFile).Trim(),
                    ["CLASSROOM_MANAGED_LAN"] = dynamicLan ? "1" : "0",
                    ["CLASSROOM_ROOM_NAME"] = RoomName(config.ServerConfig)
                }));
            for (int attempt = 0; attempt < 16; attempt++)
            {
                stop.ThrowIfCancellationRequested();
                foreach (var child in children) child.ThrowIfExited();
                if (await IsReady(api, stop))
                {
                    foreach (var child in children) child.ThrowIfExited();
                    return;
                }
                await Task.Delay(250, stop);
            }
            throw new TimeoutException("เซิร์ฟเวอร์บนเครื่องผู้ดูแลยังไม่พร้อม ตรวจ IP ของอะแดปเตอร์และพอร์ตของห้อง");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static string RoomName(string serverConfig)
    {
        try
        {
            var root = Path.GetDirectoryName(Path.GetDirectoryName(serverConfig))!;
            using var info = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "room.json")));
            if (info.RootElement.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } value)
                return value;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { }
        return Environment.MachineName;
    }

    private static async Task<bool> IsReady(ClassroomApi api, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(650));
        try
        {
            var status = await api.Get<JsonElement>("health", timeout.Token);
            return status.ValueKind == JsonValueKind.Object && status.TryGetProperty("status", out var ready) &&
                ready.ValueKind == JsonValueKind.String && ready.GetString() == "ready";
        }
        catch (Exception error) when (!stop.IsCancellationRequested &&
            error is HttpRequestException or OperationCanceledException or JsonException) { return false; }
    }

    public void Dispose()
    {
        foreach (var process in children.AsEnumerable().Reverse()) process.Dispose();
        children.Clear();
    }

    private sealed class HostedProcess : IDisposable
    {
        private readonly Process process;
        private readonly ChildProcessLifetime? owned;
        private string? diagnostic;

        public HostedProcess(string label, string executable, string[] args, Dictionary<string, string> environment)
        {
            Label = label;
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            foreach (var variable in environment) start.Environment[variable.Key] = variable.Value;
            process = new Process { StartInfo = start };
            process.OutputDataReceived += (_, line) => Remember(line.Data);
            process.ErrorDataReceived += (_, line) => Remember(line.Data);
            try
            {
                if (!process.Start()) throw new InvalidOperationException($"เปิด {label} ไม่สำเร็จ");
                owned = new ChildProcessLifetime(process);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch
            {
                owned?.Dispose();
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                process.Dispose();
                throw;
            }
        }

        private string Label { get; }

        public void ThrowIfExited()
        {
            if (process.HasExited)
                throw new IOException($"เปิด {Label} ไม่สำเร็จ (รหัส {process.ExitCode}) {Volatile.Read(ref diagnostic)}".TrimEnd());
        }

        private void Remember(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            var text = line.Trim();
            Volatile.Write(ref diagnostic, text[..Math.Min(text.Length, 180)]);
        }

        public void Dispose()
        {
            owned?.Dispose();
            process.Dispose();
        }
    }
}
