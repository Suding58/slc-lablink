using System.Net;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Classroom.Client;
using Classroom.WebFirewall;
using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;

var host = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
host.Services.AddWindowsService(options => options.ServiceName = "SLCLabLinkFirewall");
host.Services.AddHostedService<FirewallWorker>();
await host.Build().RunAsync();

sealed class FirewallWorker : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var journal = new RuntimeJournal("Student", "web-firewall");
        if (WindowsServiceHelpers.IsWindowsService())
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!identity.IsSystem)
            {
                journal.Write("firewall_service_identity_failed", reason: "LocalSystem required");
                throw new InvalidOperationException("Windows Firewall service requires the LocalSystem account.");
            }
        }
        var config = Config.Read([Path.Combine(AppContext.BaseDirectory, "firewall.json")], "firewall.json");
        var token = $"{config.DeviceId}.{config.DeviceKey}";
        var api = new ClassroomApi(config.Origin, config.CertificateSha256) { Token = token };
        var power = config.CertificateSha256 is { } pin && TlsPin.Valid(pin) && api.Origin.Scheme == "https"
            ? new PowerService() : null;
        long nextDiscovery = 0;
        using var rules = new BrowserFirewall();
        var browser = new AccountWebPolicy(config.PolicyUserSid);
        using var sites = new SiteFilter(browser.User);
        (WebPolicyIssue Issue, int HResult, bool RequestedBlock)? lastFailure = null;
        var leasePath = Path.Combine(AppContext.BaseDirectory, "firewall-lease.json");
        var lease = PolicyLeaseFile.Read<FirewallPolicyLease>(leasePath);
        void SetLease(FirewallPolicyLease? value)
        {
            if (lease == value) return;
            lease = value;
            try { PolicyLeaseFile.Save(leasePath, value); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        Guid? since = null;
        async Task WaitForChange()
        {
            // Older controllers don't advertise a token. Keep polling them
            // at the original rate, including after an interrupted request.
            if (since is { } token)
            {
                try
                {
                    await api.Get<bool>($"api/station/firewall/changed/{token:D}", stoppingToken);
                    return;
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or
                    IOException or System.Text.Json.JsonException) { }
            }
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
        try
        {
            for (; !stoppingToken.IsCancellationRequested; await WaitForChange())
            {
                since = null;
                try
                {
                    if (power is not null) await power.Poll(api, stoppingToken);
                    if (lease is { Expires: { } deadline } && deadline <= DateTimeOffset.UtcNow)
                    {
                        if (lease.BrowserRestore is { } restore) browser.Apply(restore);
                        var addresses = lease.Restore ? await Dns.GetHostAddressesAsync(api.Origin.DnsSafeHost, stoppingToken) : [];
                        rules.Apply(lease.Restore, addresses);
                        var restoreSites = lease.BrowserRestore;
                        SetLease(null);
                        try { await sites.Apply(restoreSites, api.Origin, stoppingToken); }
                        catch (Exception error) when (error is Win32Exception or FirewallPolicyException)
                        {
                            journal.Write("firewall_web_policy_failed", error: error, reason: WebPolicyIssue.FilterEngine.ToString());
                        }
                    }
                    FirewallPolicyLease policy;
                    try { policy = await api.Get<FirewallPolicyLease>("api/station/firewall/lease", stoppingToken); }
                    catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
                    { policy = new(await api.Get<bool>("api/station/firewall", stoppingToken)); }
                    since = policy.ChangeToken;
                    SetLease(policy.Expires is null ? null : policy with
                        { WebLogRequest = null, BrowserLogRequest = null, BrowserSettings = null, ChangeToken = null });
                    var enabled = policy.Expires <= DateTimeOffset.UtcNow ? policy.Restore : policy.Enabled;
                    var browserSettings = policy.Expires <= DateTimeOffset.UtcNow ? policy.BrowserRestore : policy.BrowserSettings;
                    var serviceBrowser = browser.Configured && browserSettings is { } settings && settings.Valid();
                    if (serviceBrowser) browser.Apply(browserSettings!);
                    var applied = false;
                    WebPolicyIssue? issue = null;
                    try
                    {
                        var server = api.Origin.DnsSafeHost;
                        var addresses = enabled ? await Dns.GetHostAddressesAsync(server, stoppingToken) : [];
                        if (enabled) sites.Dispose();
                        rules.Apply(enabled, addresses);
                        applied = enabled;
                        await sites.Apply(serviceBrowser ? browserSettings : null, api.Origin, stoppingToken);
                        if (lastFailure is not null) journal.Write("firewall_web_policy_recovered");
                        lastFailure = null;
                    }
                    catch (Exception error) when (error is COMException or InvalidOperationException or
                        System.Net.Sockets.SocketException or UnauthorizedAccessException or RuntimeBinderException or Win32Exception)
                    {
                        issue = error switch
                        {
                            FirewallPolicyException policyError => policyError.Issue,
                            System.Net.Sockets.SocketException => WebPolicyIssue.FirewallController,
                            Win32Exception => WebPolicyIssue.FilterEngine,
                            UnauthorizedAccessException or COMException { HResult: unchecked((int)0x80070005) } =>
                                WebPolicyIssue.FirewallPermission,
                            _ => WebPolicyIssue.FirewallRule
                        };
                        var failure = (issue.Value, error.HResult, enabled);
                        if (failure != lastFailure)
                        {
                            journal.Write("firewall_web_policy_failed", error: error, reason: issue.Value.ToString());
                            lastFailure = failure;
                        }
                    }
                    await api.Post("api/station/firewall", new FirewallReport(applied, issue is not null, enabled, issue,
                        serviceBrowser, serviceBrowser ? browser.Revision : null, serviceBrowser ? browser.Issue :
                        !browser.Configured ? WebPolicyIssue.BrowserAccountNotConfigured : null, sites.Revision), stoppingToken);
                    await SendLog(policy.WebLogRequest, WebLogSource.Firewall);
                    if (serviceBrowser) await SendLog(policy.BrowserLogRequest, WebLogSource.Browser);

                    async Task SendLog(Guid? request, WebLogSource source)
                    {
                        if (request is not { } id) return;
                        var report = WebLogReader.Read(id, source, WebLogWriter.SystemService);
                        try { await api.Post("api/station/tools/web-log", report, stoppingToken); }
                        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { }
                    }
                }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                {
                    SetLease(null);
                    sites.Dispose();
                    browser.Apply(AccessSettings.Open);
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
                    COMException or InvalidOperationException or Win32Exception or System.Net.Sockets.SocketException) { }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { api.Dispose(); }
    }
}
