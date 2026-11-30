using System.Security.Cryptography;
using System.Text.Json;
using Classroom.Client;

namespace Classroom.Server;

sealed class StationPairings
{
    private sealed record Saved(Guid Id, string? KeyHash, string? Address, DateTimeOffset? PairedAt,
        string? AdministratorName = null, string? WakeMac = null);
    private readonly object gate = new();
    private readonly string path;
    private readonly Dictionary<string, Device> devices;
    private readonly bool localTest;
    private Dictionary<string, Saved> entries;

    public StationPairings(School school, ActivityStore activity)
    {
        devices = school.Devices.ToDictionary(device => device.Id, StringComparer.Ordinal);
        localTest = new Uri(school.Origin).Scheme == "http";
        path = Path.ChangeExtension(school.Data, ".pairings.json");
        entries = File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, Saved>>(File.ReadAllText(path), Config.Json)
                ?? throw new InvalidDataException("Station pairing data is empty.")
            : new(StringComparer.Ordinal);
        var connected = activity.RememberedStations();
        var migrate = school.Devices.Where(device => connected.ContainsKey(device.Id) && !entries.ContainsKey(device.Id)).ToArray();
        if (migrate.Length == 0) return;
        var next = new Dictionary<string, Saved>(entries, StringComparer.Ordinal);
        foreach (var device in migrate) next[device.Id] = new(Guid.NewGuid(), device.KeyHash, null, null);
        Save(next);
    }

    public string? Credential(string id)
    {
        if (!devices.TryGetValue(id, out var device)) return null;
        lock (gate)
            return entries.TryGetValue(id, out var entry) ? entry.KeyHash :
                localTest ? device.KeyHash : null;
    }

    public bool Authenticate(string id, string key, out string? credential)
    {
        credential = Credential(id);
        return credential is not null && Matches(credential, key);
    }

    public Guid? PairingId(string device)
    {
        lock (gate) return entries.GetValueOrDefault(device) is { KeyHash: not null } entry ? entry.Id : null;
    }

    public bool IsPaired(string id)
    {
        lock (gate) return entries.GetValueOrDefault(id)?.KeyHash is not null;
    }

    public bool HasPairingHistory(string id)
    {
        lock (gate) return entries.ContainsKey(id);
    }

    public StationPairing[] List()
    {
        lock (gate)
            return devices.Values.Where(device => entries.GetValueOrDefault(device.Id)?.KeyHash is not null)
                .Select(device => new StationPairing(device.Id, entries[device.Id].Id, entries[device.Id].Address,
                    entries[device.Id].PairedAt, entries[device.Id].AdministratorName, entries[device.Id].WakeMac)).ToArray();
    }

    public string? AdministratorName(string id)
    {
        lock (gate) return entries.GetValueOrDefault(id)?.AdministratorName;
    }

    public bool Rename(string id, Guid pairingId, string? name)
    {
        lock (gate)
        {
            if (entries.GetValueOrDefault(id) is not { KeyHash: not null } current || current.Id != pairingId)
                return false;
            if (current.AdministratorName == name) return true;
            var next = new Dictionary<string, Saved>(entries, StringComparer.Ordinal)
            {
                [id] = current with { AdministratorName = name }
            };
            Save(next);
            return true;
        }
    }

    public bool SetWakeMac(string id, Guid pairingId, string? mac)
    {
        lock (gate)
        {
            if (entries.GetValueOrDefault(id) is not { KeyHash: not null } current || current.Id != pairingId)
                return false;
            if (current.WakeMac == mac) return true;
            var next = new Dictionary<string, Saved>(entries, StringComparer.Ordinal) { [id] = current with { WakeMac = mac } };
            Save(next);
            return true;
        }
    }

    public string? Pair(string id, Guid pairingId, string? address)
    {
        lock (gate)
        {
            if (entries.GetValueOrDefault(id)?.KeyHash is not null) return null;
            var key = School.Secret();
            var next = new Dictionary<string, Saved>(entries, StringComparer.Ordinal)
            {
                [id] = new(pairingId, Convert.ToHexString(School.HashKey(key)), address, DateTimeOffset.UtcNow)
            };
            Save(next);
            return key;
        }
    }

    public bool Unpair(string id, Guid pairingId)
    {
        lock (gate)
        {
            if (entries.GetValueOrDefault(id) is not { KeyHash: not null } current || current.Id != pairingId)
                return false;
            var next = new Dictionary<string, Saved>(entries, StringComparer.Ordinal)
            {
                [id] = new(Guid.Empty, null, null, null)
            };
            Save(next);
            return true;
        }
    }

    internal static bool Matches(string hash, string key) =>
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash), School.HashKey(key));

    private void Save(Dictionary<string, Saved> next)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(next, Config.Json));
            File.Move(temporary, path, overwrite: true);
            entries = next;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
