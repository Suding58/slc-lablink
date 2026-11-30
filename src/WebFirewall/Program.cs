using System.Net;
using System.Runtime.InteropServices;
using Classroom.Client;
using Classroom.WebFirewall;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var host = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
host.Services.AddWindowsService(options => options.ServiceName = "SLCLabLinkFirewall");
host.Services.AddHostedService<FirewallWorker>();
await host.Build().RunAsync();

sealed class FirewallWorker : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var config = Config.Read([Path.Combine(AppContext.BaseDirectory, "firewall.json")], "firewall.json");
        var token = $"{config.DeviceId}.{config.DeviceKey}";
        var api = new ClassroomApi(config.Origin, config.CertificateSha256) { Token = token };
        var power = config.CertificateSha256 is { } pin && TlsPin.Valid(pin) && api.Origin.Scheme == "https"
            ? new PowerService() : null;
        long nextDiscovery = 0;
        using var rules = new BrowserFirewall();
        var leasePath = Path.Combine(AppContext.BaseDirectory, "firewall-lease.json");
        var lease = PolicyLeaseFile.Read<FirewallPolicyLease>(leasePath);
        void SetLease(FirewallPolicyLease? value)
        {
            if (lease == value) return;
            lease = value;
            try { PolicyLeaseFile.Save(leasePath, value); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            do
            {
                try
                {
                    if (power is not null) await power.Poll(api, stoppingToken);
                    if (lease is { Expires: { } deadline } && deadline <= DateTimeOffset.UtcNow)
                    {
                        var addresses = lease.Restore ? await Dns.GetHostAddressesAsync(api.Origin.DnsSafeHost, stoppingToken) : [];
                        rules.Apply(lease.Restore, addresses);
                        SetLease(null);
                    }
                    FirewallPolicyLease policy;
                    try { policy = await api.Get<FirewallPolicyLease>("api/station/firewall/lease", stoppingToken); }
                    catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
                    { policy = new(await api.Get<bool>("api/station/firewall", stoppingToken)); }
                    SetLease(policy.Expires is null ? null : policy);
                    var enabled = policy.Expires <= DateTimeOffset.UtcNow ? policy.Restore : policy.Enabled;
                    var applied = false;
                    bool failed = false;
                    try
                    {
                        var server = api.Origin.DnsSafeHost;
                        var addresses = enabled ? await Dns.GetHostAddressesAsync(server, stoppingToken) : [];
                        rules.Apply(enabled, addresses);
                        applied = enabled;
                    }
                    catch (Exception error) when (error is COMException or InvalidOperationException or System.Net.Sockets.SocketException)
                    {
                        failed = true;
                    }
                    await api.Post("api/station/firewall", new FirewallReport(applied, failed), stoppingToken);
                }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                {
                    SetLease(null);
                    rules.Apply(false, []);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested &&
                    (error is HttpRequestException { StatusCode: null } or OperationCanceledException))
                {
                    var now = Environment.TickCount64;
                    if (now < nextDiscovery) continue;
                    nextDiscovery = now + Random.Shared.Next(4500, 7500);
                    try
                    {
                        var origin = await LanDiscovery.FindPaired(config with { Origin = api.Origin.AbsoluteUri }, stoppingToken);
                        if (origin is null) continue;
                        api.Dispose();
                        api = new ClassroomApi(origin.AbsoluteUri, config.CertificateSha256) { Token = token };
                    }
                    catch (System.Net.Sockets.SocketException) { }
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested &&
                    error is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or
                    COMException or InvalidOperationException or System.Net.Sockets.SocketException) { }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { api.Dispose(); }
    }
}
