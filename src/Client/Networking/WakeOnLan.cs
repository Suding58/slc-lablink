using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Classroom.Client;

public static class WakeOnLan
{
    public static string? NormalizeMac(string? value)
    {
        if (value is not { Length: > 0 and <= 32 } ||
            !PhysicalAddress.TryParse(value.Trim(), out var address)) return null;
        var bytes = address.GetAddressBytes();
        return bytes.Length == 6 && (bytes[0] & 1) == 0 && bytes.Any(value => value != 0)
            ? Convert.ToHexString(bytes) : null;
    }

    public static string? DetectEthernetMac(Uri server)
    {
        if (!IPAddress.TryParse(server.DnsSafeHost, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            IPAddress.IsLoopback(address)) return null;
        try
        {
            using var route = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            route.Connect(new IPEndPoint(address, server.Port));
            if (route.LocalEndPoint is not IPEndPoint local) return null;
            var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(item =>
                item.OperationalStatus == OperationalStatus.Up &&
                (item.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or
                    NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx) &&
                item.GetIPProperties().UnicastAddresses.Any(entry => entry.Address.Equals(local.Address)));
            return NormalizeMac(adapter?.GetPhysicalAddress().ToString());
        }
        catch (Exception error) when (error is SocketException or NetworkInformationException) { return null; }
    }
}
