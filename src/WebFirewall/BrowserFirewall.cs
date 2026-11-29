using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Classroom.WebFirewall;

internal sealed class BrowserFirewall : IDisposable
{
    private const string Group = "SLC LabLink Web Firewall (543b42ba)";
    private static readonly string[] BrowserPaths =
    [
        "Microsoft/Edge/Application/msedge.exe", "Google/Chrome/Application/chrome.exe", "Mozilla Firefox/firefox.exe",
        "BraveSoftware/Brave-Browser/Application/brave.exe", "Vivaldi/Application/vivaldi.exe", "Opera/opera.exe"
    ];
    private string? applied;

    public void Apply(bool enabled, IPAddress[] controller)
    {
        if (enabled && controller.Length == 0) throw new InvalidOperationException("Controller address is unavailable.");
        var exceptions = enabled ? ExceptController(controller) : "";
        var programs = enabled ? FindBrowsers() : [];
        var state = exceptions + "|" + string.Join('|', programs);
        if (applied == state) return;

        dynamic policy = Open("HNetCfg.FwPolicy2");
        dynamic collection = policy.Rules;
        if (enabled)
        {
            int activeProfiles = policy.CurrentProfileTypes;
            if (activeProfiles == 0 || (int)policy.LocalPolicyModifyState != 0 ||
                new[] { 1, 2, 4 }.Any(profile => (activeProfiles & profile) != 0 && !(bool)policy.FirewallEnabled[profile]))
                throw new InvalidOperationException("Windows Firewall or local rules are disabled for an active profile.");
        }
        Clear(collection);
        try
        {
            if (enabled)
            {
                Add(collection, "TCP web", protocol: 6, remote: exceptions);
                Add(collection, "UDP web", protocol: 17, remote: exceptions);
                foreach (var (program, index) in programs.Select((path, index) => (path, index)))
                    Add(collection, $"Browser {index + 1}", program: program);
            }
            applied = state;
        }
        catch
        {
            applied = null;
            Clear(collection);
            throw;
        }
    }

    private static string[] FindBrowsers()
    {
        var roots = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Where(root => !string.IsNullOrEmpty(root)).Distinct(StringComparer.OrdinalIgnoreCase);
        return roots.SelectMany(root => BrowserPaths.Select(path => Path.GetFullPath(Path.Combine(root, path))))
            .Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static string ExceptController(IPAddress[] controller)
    {
        var excluded = controller.Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToArray();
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
        if (protocol is not null)
        {
            rule.RemotePorts = "80,443,8080,8443";
            rule.RemoteAddresses = remote!;
        }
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

    public void Dispose()
    {
        applied = null;
        Apply(false, []);
    }
}
