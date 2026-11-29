using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Classroom.Client;

namespace Classroom.Desktop;

public sealed class LanTrafficMeter
{
    private sealed record Sample(string Id, long Received, long Sent, long Timestamp);

    private Uri? endpoint;
    private Sample? previous;
    private StatusItem? indicator;
    private long lastRead;

    public StatusItem? Read(Uri? origin, bool followLocalLan = false)
    {
        if (endpoint != origin)
        {
            endpoint = origin;
            previous = null;
            indicator = null;
            lastRead = 0;
        }
        if (origin is null || !IPAddress.TryParse(origin.IdnHost, out var address) ||
            !LanDiscovery.IsLanAddress(address) || IPAddress.IsLoopback(address)) return null;

        var now = Stopwatch.GetTimestamp();
        if (lastRead != 0 && Stopwatch.GetElapsedTime(lastRead, now) < TimeSpan.FromSeconds(2)) return indicator;
        lastRead = now;

        try
        {
            var adapters = NetworkInterface.GetAllNetworkInterfaces().Where(item => item.OperationalStatus == OperationalStatus.Up &&
                item.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)).ToArray();
            var adapter = FindAdapter(adapters, address);
            if (adapter is null)
            {
                var local = followLocalLan
                    ? IPAddress.TryParse(LanDiscovery.PreferredOrigin(origin)?.IdnHost, out var preferred) ? preferred : null
                    : LocalAddress(address, origin.Port);
                adapter = FindAdapter(adapters, local);
            }
            if (adapter is not null)
            {
                var stats = adapter.GetIPStatistics();
                var sample = new Sample(adapter.Id, stats.BytesReceived, stats.BytesSent, now);
                var baseline = previous;
                previous = sample;
                if (baseline is not null && baseline.Id == sample.Id && sample.Received >= baseline.Received && sample.Sent >= baseline.Sent)
                {
                    var seconds = Stopwatch.GetElapsedTime(baseline.Timestamp, sample.Timestamp).TotalSeconds;
                    var receive = FormatRate((sample.Received - baseline.Received) / seconds);
                    var send = FormatRate((sample.Sent - baseline.Sent) / seconds);
                    var tip = $"รับ {receive} · ส่ง {send}\nรวมทุกโปรแกรมบนอะแดปเตอร์ {adapter.Name}";
                    return indicator = new("sort-horizontal", $"LAN ↓ {receive}  ↑ {send}", Detail: tip);
                }
                return indicator = null;
            }
        }
        catch (Exception error) when (error is NetworkInformationException or SocketException or PlatformNotSupportedException) { }

        previous = null;
        return indicator = null;
    }

    private static NetworkInterface? FindAdapter(IEnumerable<NetworkInterface> adapters, IPAddress? address) =>
        address is null ? null : adapters.FirstOrDefault(adapter =>
            adapter.GetIPProperties().UnicastAddresses.Any(local => local.Address.Equals(address)));

    private static IPAddress? LocalAddress(IPAddress remote, int port)
    {
        using var route = new Socket(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        // Selecting the route via UDP does not transmit a packet.
        route.Connect(remote, port);
        return (route.LocalEndPoint as IPEndPoint)?.Address;
    }

    private static string FormatRate(double bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024 * 1024):0.#} MiB/s" :
        bytes >= 1024 ? $"{bytes / 1024:0.#} KiB/s" : $"{bytes:0} B/s";
}
