using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Classroom.Client;

public static partial class LanDiscovery
{
    public const int RoomOfferPort = 55002;
    public const int MaxRoomNameLength = 80;
    private const string RoomOfferProtocol = "slc-lablink-room-offer-v1";
    private sealed record RoomOffer(string Protocol, string Name, int Port, string Fingerprint);

    public static string? PairingRoomName(string? name)
    {
        var label = name?.Trim();
        return label is { Length: > 0 and <= MaxRoomNameLength } && !label.Any(char.IsControl) ? label : null;
    }

    public static string RoomLabel(string name)
    {
        return PairingRoomName(new string(name.Where(ch => !char.IsControl(ch)).Take(MaxRoomNameLength).ToArray())) ?? "SLC LabLink";
    }

    // Advertise only on the configured LAN adapter or its active replacement.
    public static async Task OfferRoom(Uri configured, string name, string fingerprint, CancellationToken stop)
    {
        var packet = JsonSerializer.SerializeToUtf8Bytes(
            new RoomOffer(RoomOfferProtocol, RoomLabel(name), configured.Port, fingerprint), Config.Json);
        IPAddress? bound = null;
        UdpClient? sender = null;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1500));
            do
            {
                var adapters = Adapters();
                var adapter = adapters.FirstOrDefault(item => item.Address.ToString() == configured.IdnHost)
                    ?? adapters.FirstOrDefault(item => item.Gateway) ?? adapters.FirstOrDefault();
                if (adapter is null) continue;
                try
                {
                    if (sender is null || !adapter.Address.Equals(bound))
                    {
                        sender?.Dispose();
                        sender = null;
                        sender = new UdpClient(new IPEndPoint(adapter.Address, 0)) { EnableBroadcast = true };
                        bound = adapter.Address;
                    }
                    var broadcast = Broadcast(adapter.Address, adapter.Mask);
                    var peers = KnownPeers(adapter.Index).Where(peer =>
                        !peer.Equals(adapter.Address) && !peer.Equals(broadcast) && SameSubnet(adapter, peer));
                    foreach (var target in peers.Prepend(broadcast).Distinct().Take(65))
                    {
                        try { await sender.SendAsync(packet, new IPEndPoint(target, RoomOfferPort), stop); }
                        catch (SocketException) { }
                    }
                }
                catch (SocketException) { } // A LAN address might change between detection and binding.
            } while (await timer.WaitForNextTickAsync(stop));
        }
        finally { sender?.Dispose(); }
    }

    private static async Task<LanRoom[]> ReceiveRoomOffers(Adapter[] adapters, CancellationToken stop)
    {
        var rooms = new Dictionary<(string Pin, Uri Origin), LanRoom>();
        try
        {
            using var listener = new UdpClient(AddressFamily.InterNetwork);
            listener.ExclusiveAddressUse = true;
            listener.Client.Bind(new IPEndPoint(IPAddress.Any, RoomOfferPort));
            while (!stop.IsCancellationRequested && rooms.Count < 32)
            {
                var received = await listener.ReceiveAsync(stop);
                var source = received.RemoteEndPoint.Address;
                if (!adapters.Any(item => SameSubnet(item, source))) continue;
                var offer = Read<RoomOffer>(received.Buffer);
                if (offer is not { Protocol: RoomOfferProtocol, Name.Length: > 0 and <= 80 } ||
                    offer.Name.Any(char.IsControl) || offer.Port is < 1 or > 65535 ||
                    offer.Fingerprint is null || !TlsPin.Valid(offer.Fingerprint)) continue;
                var origin = new UriBuilder("https", source.ToString(), offer.Port).Uri;
                var pin = offer.Fingerprint.ToUpperInvariant();
                rooms.TryAdd((pin, origin), new(offer.Name, origin, pin));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (SocketException) { } // The original discovery and direct HTTPS remain available.
        return rooms.Values.ToArray();
    }

    private static IPAddress[] KnownPeers(int adapterIndex)
    {
        if (!OperatingSystem.IsWindows() || adapterIndex == 0) return [];
        // Read only previously resolved IPv4 neighbors. No subnet sweep or port enumeration.
        uint bytes = 0;
        const uint insufficientBuffer = 122;
        if (GetIpNetTable(0, ref bytes, false) != insufficientBuffer || bytes is < 4 or > 1_048_576) return [];
        uint capacity = bytes;
        nint table = Marshal.AllocHGlobal((int)capacity);
        try
        {
            if (GetIpNetTable(table, ref bytes, false) != 0) return [];
            int first = Marshal.OffsetOf<NeighborTable>(nameof(NeighborTable.First)).ToInt32();
            int size = Marshal.SizeOf<Neighbor>();
            int count = Math.Clamp(Marshal.ReadInt32(table), 0, ((int)capacity - first) / size);
            var addresses = new List<IPAddress>();
            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<Neighbor>(table + first + i * size);
                if (row.InterfaceIndex == adapterIndex && row.PhysicalLength > 0 && row.Type == 3)
                    addresses.Add(new IPAddress(BitConverter.GetBytes(row.Address)));
            }
            return addresses.ToArray();
        }
        finally { Marshal.FreeHGlobal(table); }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct NeighborTable { public uint Count; public Neighbor First; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Neighbor
    {
        public int InterfaceIndex;
        public uint PhysicalLength;
        public ulong PhysicalAddress;
        public uint Address;
        public uint Type;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpNetTable(nint table, ref uint length, [MarshalAs(UnmanagedType.Bool)] bool order);
}
