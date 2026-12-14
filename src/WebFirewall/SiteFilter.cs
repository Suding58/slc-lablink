using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using Classroom.Client;
using Microsoft.Win32;

namespace Classroom.WebFirewall;

internal sealed class SiteFilter(SecurityIdentifier? user) : IDisposable
{
    private readonly WfpBrowserFilter filter = new();
    private string? active;
    private long refreshAt;
    private string[] installedPrograms = [];
    private HashSet<IPAddress> installedAddresses = [];
    public string? Revision { get; private set; }

    public async Task Apply(AccessSettings? settings, Uri controller, CancellationToken stop)
    {
        if (user is null || settings is null || settings.Web is not (AccessMode.AllowOnly or AccessMode.BlockListed))
        {
            Dispose();
            return;
        }

        var revision = BrowserRules.From(settings).Revision!;
        if (revision == Revision && Environment.TickCount64 < refreshAt) return;
        Revision = null;
        var allowOnly = settings.Web == AccessMode.AllowOnly;
        // A path-specific block must never cut off the entire host. The browser
        // enforces paths and queries, which WFP cannot see inside HTTPS.
        var hosts = settings.WebList(settings.Web).Select(AccessSettings.NormalizeWebEntry)
            .Select(entry => AccessSettings.WebUri(entry) is { } uri ? (allowOnly ? uri.IdnHost : null) : entry)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!allowOnly && hosts.Length == 0)
        {
            Dispose();
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var lookup = hosts.Select(host => ResolveSite(host, timeout.Token)).ToArray();
        var manager = await Resolve(controller.IdnHost, timeout.Token);
        var resolutions = await Task.WhenAll(lookup);
        stop.ThrowIfCancellationRequested();
        if (manager.Length == 0)
        {
            Dispose();
            throw new FirewallPolicyException(WebPolicyIssue.FirewallController);
        }
        var addresses = resolutions.SelectMany(result => result).ToHashSet();
        var exempt = manager.Append(IPAddress.Loopback).Append(IPAddress.IPv6Loopback);
        if (allowOnly) addresses.UnionWith(exempt);
        else addresses.ExceptWith(exempt);

        var programs = BrowserFirewall.FindBrowsers(LocalAppData(user));
        if (programs.Length == 0)
        {
            Dispose();
            throw new FirewallPolicyException(WebPolicyIssue.FilterBrowser);
        }

        if (active != revision || !installedAddresses.SetEquals(addresses) || !installedPrograms.SequenceEqual(programs))
        {
            try { filter.Replace(user, programs, allowOnly, addresses.ToArray()); }
            catch (Win32Exception)
            {
                Dispose();
                throw;
            }
            active = revision;
            installedPrograms = programs;
            installedAddresses = addresses;
        }
        if (resolutions.Any(result => result.Length == 0))
            throw new FirewallPolicyException(WebPolicyIssue.FilterDns);
        Revision = revision;
        refreshAt = Environment.TickCount64 + 15_000;
    }

    private static string? LocalAppData(SecurityIdentifier sid)
    {
        using var profile = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid.Value);
        return profile?.GetValue("ProfileImagePath") is string root && Path.IsPathFullyQualified(root) &&
            !root.StartsWith(@"\\", StringComparison.Ordinal) ? Path.Combine(root, "AppData", "Local") : null;
    }

    private static async Task<IPAddress[]> ResolveSite(string host, CancellationToken stop)
    {
        var root = Resolve(host, stop);
        if (!host.Contains('.') || IPAddress.TryParse(host, out _)) return await root;
        var www = Resolve("www." + host, stop);
        return [.. await root, .. await www];
    }

    private static async Task<IPAddress[]> Resolve(string host, CancellationToken stop)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, stop);
            return addresses.Select(ip => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToArray();
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException or ArgumentException)
        { return []; }
    }

    public void Dispose()
    {
        filter.Dispose();
        active = Revision = null;
        installedAddresses.Clear();
        installedPrograms = [];
    }
}
