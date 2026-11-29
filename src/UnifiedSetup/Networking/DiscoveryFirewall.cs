using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Classroom.Client;

namespace ClassroomSetupPreview;

internal sealed class DiscoveryFirewall(string name) : IDisposable
{
    private const string Group = "SLC LabLink LAN discovery";

    public static DiscoveryFirewall? TryOpenInstaller()
    {
        if (!Installer.IsAdmin || Environment.ProcessPath is not { } executable) return null;
        var name = $"{Group} Setup {Environment.ProcessId}";
        try
        {
            Allow(executable, name);
            return new(name);
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException) { return null; }
    }

    public static void AllowInstalled(string executable)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(executable.ToUpperInvariant()))[..12]);
        Allow(executable, $"{Group} User {id}");
    }

    private static void Allow(string executable, string ruleName)
    {
        dynamic policy = Open("HNetCfg.FwPolicy2");
        dynamic rule = Open("HNetCfg.FWRule");
        rule.Name = ruleName;
        rule.Grouping = Group;
        rule.Direction = 1;
        rule.Action = 1;
        rule.Enabled = true;
        rule.Profiles = 7;
        rule.ApplicationName = executable;
        rule.Protocol = 17;
        rule.LocalPorts = LanDiscovery.RoomOfferPort.ToString(CultureInfo.InvariantCulture);
        rule.RemoteAddresses = "LocalSubnet";
        policy.Rules.Add(rule);
    }

    public void Dispose()
    {
        try
        {
            dynamic policy = Open("HNetCfg.FwPolicy2");
            policy.Rules.Remove(name);
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException) { }
    }

    private static dynamic Open(string id) => Activator.CreateInstance(Type.GetTypeFromProgID(id, throwOnError: true)!)!;
}
