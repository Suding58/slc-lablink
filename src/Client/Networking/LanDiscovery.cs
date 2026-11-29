using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Classroom.Client;

public sealed record LanRoom(string Name, Uri Origin, string CertificateSha256)
{
    public override string ToString() => $"{Name} · {Origin.Authority}";
}

public static partial class LanDiscovery
{
    public const int Port = 55001;
    private const string Protocol = "slc-lablink-discovery-v1";
    private const int MaxPacket = 768;
    private sealed record Probe(string Protocol, string Nonce);
    private sealed record Reply(string Protocol, string Nonce, string Name, int Port, string Fingerprint);
    private sealed record Adapter(IPAddress Address, IPAddress Mask, bool Gateway, int Index);

    public static bool IsLanAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var octets = address.GetAddressBytes();
        return octets[0] is 10 or 127 || octets[0] == 172 && octets[1] is >= 16 and <= 31 ||
            octets[0] == 192 && octets[1] == 168 || octets[0] == 169 && octets[1] == 254;
    }

    public static Uri? PreferredOrigin(Uri configured)
    {
        var adapters = Adapters();
        if (adapters.Any(item => item.Address.ToString() == configured.IdnHost)) return configured;
        var preferred = adapters.FirstOrDefault(item => item.Gateway) ?? adapters.FirstOrDefault();
        return preferred is null ? null : new UriBuilder(configured) { Host = preferred.Address.ToString() }.Uri;
    }

    public static async Task<LanRoom[]> Find(CancellationToken stop, bool receiveRoomOffers = false)
    {
        var adapters = Adapters();
        if (adapters.Length == 0) return [];
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var query = JsonSerializer.SerializeToUtf8Bytes(new Probe(Protocol, nonce), Config.Json);
        using var client = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(receiveRoomOffers ? TimeSpan.FromMilliseconds(2600) : TimeSpan.FromMilliseconds(1600));
        var offers = receiveRoomOffers ? ReceiveRoomOffers(adapters, deadline.Token) : Task.FromResult<LanRoom[]>([]);
        foreach (var target in adapters.Select(item => Broadcast(item.Address, item.Mask)).Distinct())
        {
            try { await client.SendAsync(query, new IPEndPoint(target, Port), stop); }
            catch (SocketException) { }
        }
        var rooms = new Dictionary<(string Pin, string Authority), LanRoom>();
        while (!deadline.IsCancellationRequested && rooms.Count < 32)
        {
            try
            {
                var packet = await client.ReceiveAsync(deadline.Token);
                var address = packet.RemoteEndPoint.Address;
                if (packet.RemoteEndPoint.Port != Port || !adapters.Any(item => SameSubnet(item, address))) continue;
                var reply = Read<Reply>(packet.Buffer);
                if (reply is not { Protocol: Protocol, Name.Length: > 0 and <= 80 } || reply.Nonce != nonce ||
                    reply.Name.Any(char.IsControl) || reply.Port is < 1 or > 65535 ||
                    reply.Fingerprint is null || !TlsPin.Valid(reply.Fingerprint)) continue;
                var origin = new UriBuilder("https", address.ToString(), reply.Port).Uri;
                var pin = reply.Fingerprint.ToUpperInvariant();
                rooms.TryAdd((pin, origin.Authority), new(reply.Name, origin, pin));
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { break; }
            catch (SocketException) { break; }
        }
        stop.ThrowIfCancellationRequested();
        return rooms.Values.Concat(await offers).DistinctBy(room => (room.CertificateSha256, room.Origin))
            .OrderBy(room => room.Name).ThenBy(room => room.Origin.Authority).ToArray();
    }

    public static async Task<Uri?> FindPaired(AgentConfig config, CancellationToken stop, bool receiveRoomOffers = false)
    {
        if (config.CertificateSha256 is not { } pin || config.DeviceKey is null || config.DeviceId is null) return null;
        var rooms = await Find(stop, receiveRoomOffers);
        var original = new Uri(config.Origin);
        foreach (var room in rooms.Where(room => room.Origin != original &&
            string.Equals(room.CertificateSha256, pin, StringComparison.OrdinalIgnoreCase)))
        {
            using var api = new ClassroomApi(room.Origin.AbsoluteUri, pin, TimeSpan.FromSeconds(2))
                { Token = $"{config.DeviceId}.{config.DeviceKey}" };
            try
            {
                var identity = await api.Get<JsonElement>("api/station/connection", stop);
                if (identity.TryGetProperty("deviceId", out var id) && id.GetString() == config.DeviceId)
                    return room.Origin;
            }
            catch (Exception error) when (!stop.IsCancellationRequested &&
                error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException) { }
        }
        return null;
    }

    public static async Task Respond(string roomName, int httpsPort, string fingerprint, CancellationToken stop)
    {
        var name = RoomLabel(roomName);
        using var listener = new UdpClient(AddressFamily.InterNetwork);
        listener.ExclusiveAddressUse = true;
        listener.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
        var lastReplies = new Dictionary<IPAddress, long>();
        Adapter[] adapters = [];
        long refreshAt = 0;
        while (!stop.IsCancellationRequested)
        {
            var packet = await listener.ReceiveAsync(stop);
            var probe = Read<Probe>(packet.Buffer);
            if (probe is not { Protocol: Protocol, Nonce.Length: 32 } || !probe.Nonce.All(Uri.IsHexDigit)) continue;
            var address = packet.RemoteEndPoint.Address;
            var now = Environment.TickCount64;
            if (now >= refreshAt)
            {
                adapters = Adapters();
                refreshAt = now + 1500;
            }
            if (!adapters.Any(adapter => SameSubnet(adapter, address))) continue;
            if (lastReplies.TryGetValue(address, out var last) && now - last < 300) continue;
            if (lastReplies.Count >= 256) lastReplies.Clear();
            lastReplies[address] = now;
            var reply = JsonSerializer.SerializeToUtf8Bytes(new Reply(Protocol, probe.Nonce, name, httpsPort, fingerprint), Config.Json);
            try { await listener.SendAsync(reply, packet.RemoteEndPoint, stop); }
            catch (SocketException) { }
        }
    }

    private static T? Read<T>(byte[] packet) where T : class
    {
        if (packet.Length is 0 or > MaxPacket) return null;
        try { return JsonSerializer.Deserialize<T>(packet, Config.Json); }
        catch (JsonException) { return null; }
    }

    private static Adapter[] Adapters()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                    adapter.Supports(NetworkInterfaceComponent.IPv4) &&
                    adapter.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .SelectMany(adapter =>
                {
                    var properties = adapter.GetIPProperties();
                    var gateway = properties.GatewayAddresses.Any(item => item.Address.AddressFamily == AddressFamily.InterNetwork);
                    var index = properties.GetIPv4Properties()?.Index ?? 0;
                    return properties.UnicastAddresses.Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork &&
                        IsLanAddress(item.Address) && !IPAddress.IsLoopback(item.Address) && item.PrefixLength is > 0 and < 31)
                        .Select(item => new Adapter(item.Address, item.IPv4Mask, gateway, index));
                }).ToArray();
        }
        catch (NetworkInformationException) { return []; }
    }

    private static bool SameSubnet(Adapter adapter, IPAddress candidate) =>
        IsLanAddress(candidate) && !IPAddress.IsLoopback(candidate) &&
        Broadcast(adapter.Address, adapter.Mask).Equals(Broadcast(candidate, adapter.Mask));

    private static IPAddress Broadcast(IPAddress address, IPAddress mask) => new(address.GetAddressBytes()
        .Zip(mask.GetAddressBytes(), (ip, netmask) => (byte)(ip | ~netmask)).ToArray());
}
