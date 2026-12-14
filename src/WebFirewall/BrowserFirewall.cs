using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using Classroom.Client;

namespace Classroom.WebFirewall;

internal sealed class BrowserFirewall : IDisposable
{
    private const string Group = "SLC LabLink Web Firewall (543b42ba)";
    private static readonly string[] BrowserPaths =
    [
        "Microsoft/Edge/Application/msedge.exe", "Google/Chrome/Application/chrome.exe", "Mozilla Firefox/firefox.exe",
        "BraveSoftware/Brave-Browser/Application/brave.exe", "Vivaldi/Application/vivaldi.exe", "Opera/opera.exe",
        "Opera GX/opera.exe"
    ];
    private string? applied;
    private long verifyAt;
    private Dictionary<string, RuleState> expected = [];

    private sealed record RuleState(bool Enabled, int Direction, int Action, int Profiles, int Protocol,
        string? Program, string? Ports, string? Addresses);

    public void Apply(bool enabled, IPAddress[] controller)
    {
        if (enabled && controller.Length == 0) throw new FirewallPolicyException(WebPolicyIssue.FirewallController);
        var exceptions = enabled ? ExceptController(controller) : "";
        var programs = enabled ? FindBrowsers() : [];
        var state = exceptions + "|" + string.Join('|', programs);
        if (applied == state && Environment.TickCount64 < verifyAt) return;

        dynamic policy = Open("HNetCfg.FwPolicy2");
        dynamic collection = policy.Rules;
        if (enabled)
        {
            int activeProfiles = policy.CurrentProfileTypes;
            if (activeProfiles == 0 ||
                new[] { 1, 2, 4 }.Any(profile => (activeProfiles & profile) != 0 && !(bool)policy.FirewallEnabled[profile]))
                throw new FirewallPolicyException(WebPolicyIssue.FirewallDisabled);
            // The Windows inbound-only restriction leaves these outbound rules available.
            if ((int)policy.LocalPolicyModifyState is not (0 or 2))
                throw new FirewallPolicyException(WebPolicyIssue.FirewallManaged);
        }
        if (applied == state && RulesMatch(collection))
        {
            verifyAt = Environment.TickCount64 + 15_000;
            return;
        }
        Clear(collection);
        try
        {
            if (enabled)
            {
                Add(collection, "TCP web", protocol: 6, remote: exceptions);
                Add(collection, "UDP web", protocol: 17, remote: exceptions);
                foreach (var (program, index) in programs.Select((path, index) => (path, index)))
                    Add(collection, $"Browser {index + 1}", remote: exceptions, program: program);
            }
            Dictionary<string, RuleState>? saved = ReadOwnedRules(collection);
            if (saved?.Count != (enabled ? programs.Length + 2 : 0))
                throw new InvalidOperationException("Windows Firewall did not retain the requested rules.");
            expected = saved;
            applied = state;
            verifyAt = Environment.TickCount64 + 15_000;
        }
        catch
        {
            applied = null;
            Clear(collection);
            throw;
        }
    }

    internal static string[] FindBrowsers(string? localAppData = null)
    {
        var roots = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Where(root => !string.IsNullOrEmpty(root)).Distinct(StringComparer.OrdinalIgnoreCase);
        if (localAppData is not null)
            roots = roots.Concat([localAppData, Path.Combine(localAppData, "Programs")]);
        return roots.SelectMany(root => BrowserPaths.Select(path => Path.GetFullPath(Path.Combine(root, path))))
            .Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static string ExceptController(IPAddress[] controller)
    {
        var excluded = controller.Append(IPAddress.Loopback).Append(IPAddress.IPv6Loopback)
            .Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToArray();
        return string.Join(',', Ranges(AddressFamily.InterNetwork, 4)
            .Concat(Ranges(AddressFamily.InterNetworkV6, 16)));

        IEnumerable<string> Ranges(AddressFamily family, int length)
        {
            var addresses = excluded.Where(ip => ip.AddressFamily == family)
                .Select(ip => new BigInteger(ip.GetAddressBytes(), isUnsigned: true, isBigEndian: true)).Distinct().Order().ToArray();
            BigInteger first = 0, maximum = (BigInteger.One << (8 * length)) - 1;
            foreach (var address in addresses)
            {
                if (first < address) yield return Format(first, address - 1, length);
                first = address + 1;
            }
            if (first <= maximum) yield return Format(first, maximum, length);
        }
    }

    private static string Format(BigInteger low, BigInteger high, int length)
    {
        string Ip(BigInteger number)
        {
            var bytes = number.ToByteArray(isUnsigned: true, isBigEndian: true);
            var padded = new byte[length];
            bytes.CopyTo(padded, length - bytes.Length);
            return new IPAddress(padded).ToString();
        }
        return low == high ? Ip(low) : $"{Ip(low)}-{Ip(high)}";
    }

    private static dynamic Open(string id) => Activator.CreateInstance(Type.GetTypeFromProgID(id, throwOnError: true)!)!;

    private static void Add(dynamic collection, string suffix, int? protocol = null, string? remote = null, string? program = null)
    {
        dynamic rule = Open("HNetCfg.FWRule");
        rule.Name = Group + " " + suffix;
        rule.Grouping = Group;
        rule.Direction = 2;
        rule.Action = 0;
        rule.Profiles = 7;
        rule.Protocol = protocol ?? 256;
        rule.Enabled = true;
        if (program is not null) rule.ApplicationName = program;
        if (protocol is not null) rule.RemotePorts = "80,443,8080,8443";
        if (remote is not null) rule.RemoteAddresses = remote;
        collection.Add(rule);
    }

    private static void Clear(dynamic collection)
    {
        var names = new List<string>();
        foreach (var candidate in (System.Collections.IEnumerable)collection)
        {
            dynamic rule = candidate;
            if (rule.Grouping == Group && ((string)rule.Name).StartsWith(Group + " ", StringComparison.Ordinal))
                names.Add((string)rule.Name);
        }
        foreach (var name in names) collection.Remove(name);
    }

    private bool RulesMatch(dynamic collection)
    {
        Dictionary<string, RuleState>? current = ReadOwnedRules(collection);
        return current is not null && current.Count == expected.Count &&
            expected.All(rule => current.TryGetValue(rule.Key, out var actual) && rule.Value == actual);
    }

    private static Dictionary<string, RuleState>? ReadOwnedRules(dynamic collection)
    {
        var rules = new Dictionary<string, RuleState>(StringComparer.Ordinal);
        foreach (var candidate in (System.Collections.IEnumerable)collection)
        {
            dynamic rule = candidate;
            string name = rule.Name;
            if (rule.Grouping != Group || !name.StartsWith(Group + " ", StringComparison.Ordinal)) continue;
            int protocol = rule.Protocol;
            var state = new RuleState(rule.Enabled, rule.Direction, rule.Action, rule.Profiles, protocol,
                rule.ApplicationName, protocol is 6 or 17 ? (string?)rule.RemotePorts : null, rule.RemoteAddresses);
            if (!rules.TryAdd(name, state)) return null;
        }
        return rules;
    }

    public void Dispose()
    {
        applied = null;
        Apply(false, []);
    }
}

internal sealed class FirewallPolicyException(WebPolicyIssue issue) : InvalidOperationException
{
    public WebPolicyIssue Issue { get; } = issue;
}
