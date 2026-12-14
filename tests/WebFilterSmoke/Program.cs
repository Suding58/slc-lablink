using System.Net;
using System.Security.Principal;
using Classroom.Client;
using Classroom.Student;
using Classroom.WebFirewall;

static void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    Console.WriteLine("PASS " + label);
}

var block = AccessSettings.Open with { Web = AccessMode.BlockListed, Websites = ["https://www.example.com/"] };
var allow = block with { Web = AccessMode.AllowOnly };
foreach (var address in new[] { "example.com", "www.example.com/login", "https://cdn.example.com/document" })
{
    var tab = BrowserAddress.Parse(address)!;
    Check(tab.IsRestricted(block) && !tab.IsRestricted(allow), "selected site " + address);
}
foreach (var address in new[] { "notexample.com", "https://example.com.other.test" })
{
    var tab = BrowserAddress.Parse(address)!;
    Check(!tab.IsRestricted(block) && tab.IsRestricted(allow), "unrelated site " + address);
}
Check(BrowserAddress.Parse("search query") is null, "ignore search text");
var denied = new WebBlockPage(block, "example.com");
Check(denied.Html.Contains("ไม่อนุญาตให้เข้าเว็บไซต์นี้") && !denied.Html.Contains("<a "), "deny notice with no links");
var permitted = new WebBlockPage(allow with { Websites = ["example.com", "https://www.example.com/",
    "https://lessons.example.test/intro?unit=1&group=3", "file:///C:/test", "javascript:alert(1)"] }, "<script>alert(1)</script>");
var links = System.Text.RegularExpressions.Regex.Matches(permitted.Html, "href=\"([^\"]+)\"")
    .Select(match => match.Groups[1].Value).ToArray();
Check(permitted.Html.Contains("อนุญาตเฉพาะเว็บไซต์ในรายการนี้เท่านั้น") && links.Length == 2,
    "deduplicate sites and only offer valid HTTP(S) links");
Check(permitted.Destination(links[0])?.AbsoluteUri == "https://example.com/" &&
    permitted.Destination(links[1])?.Query == "?unit=1&group=3", "preserve exact approved destination");
Check(!permitted.Html.Contains("<script>") && !permitted.Html.Contains("unit=1") &&
    permitted.Destination("https://unlisted.test/") is null &&
    new WebBlockPage(allow, "example.test").Destination(links[0]) is null, "no injection, query display or stale navigation");
Check(new WebBlockPage(allow with { Websites = [] }, null).Html.Contains("ยังไม่มีเว็บไซต์ที่อนุญาต"),
    "empty approved list");
Check(new WebBlockPage(block with { Web = AccessMode.BlockAll }, null).Html.Contains("ปิดการเข้าเว็บไซต์ทั้งหมด"),
    "block all notice");
Check(!BrowserAddress.Parse("example.com")!.IsRestricted(block with { Web = AccessMode.Open }),
    "the same tab is released when rules are turned off");
using (var site = new BlockNoticeSite(block))
using (var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }))
{
    var notice = site.Address("example.com");
    Check(notice.IsLoopback && notice.Scheme == "http" && !notice.AbsoluteUri.Contains("example.com") &&
        site.IsNotice(BrowserAddress.Parse(notice.Authority + notice.AbsolutePath)) &&
        !site.IsNotice(BrowserAddress.Parse("http://127.0.0.1:9999/other")), "notice uses a private loopback route");
    using var deniedTab = await http.GetAsync(notice);
    var revision = deniedTab.Headers.GetValues("X-SLC-Revision").Single();
    var html = await deniedTab.Content.ReadAsStringAsync();
    Check(deniedTab.IsSuccessStatusCode && deniedTab.Headers.CacheControl?.NoStore == true &&
        html.Contains("ไม่อนุญาตให้เข้าเว็บไซต์นี้") && html.Contains(revision), "real block page and revision");
    Check((await http.GetAsync(new Uri(notice, "/slc/blocked/fake"))).StatusCode == HttpStatusCode.NotFound &&
        (await http.GetAsync(notice + "?url=https://example.com")).StatusCode == HttpStatusCode.NotFound,
        "reject forged notices and external destinations");
    site.Update(allow with { Websites = ["learn.example", "javascript:alert(1)"] });
    using var changed = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, notice));
    html = await http.GetStringAsync(notice);
    Check(changed.Headers.GetValues("X-SLC-Revision").Single() != revision &&
        html.Contains("href=\"https://learn.example/\"") && !html.Contains("slc.invalid") && !html.Contains("javascript:"),
        "active tab can update and open approved HTTP(S) links in the same browser");
    site.Update(AccessSettings.Open);
    Check((await http.GetStringAsync(notice)).Contains("เปิดให้เข้าเว็บไซต์แล้ว"), "release after turning rules off");
}
using var identity = WindowsIdentity.GetCurrent();
using var filter = new SiteFilter(identity.User);
var manager = new Uri("https://192.0.2.10:5078/");
var one = IPAddress.Parse("192.0.2.11");
var v6 = IPAddress.Parse("2001:db8::1");
var list = allow with { Websites = ["https://192.0.2.11/lesson", "https://[2001:db8::1]/"] };
await filter.Apply(list, manager, default);
Check(WfpBrowserFilter.Allow && WfpBrowserFilter.Addresses.SetEquals([one, v6, IPAddress.Loopback,
    IPAddress.IPv6Loopback, IPAddress.Parse(manager.Host)]), "allow IPv4, IPv6, loopback and controller");
Check(filter.Revision == BrowserRules.From(list).Revision, "revision after apply");
await filter.Apply(list, manager, default);
Check(WfpBrowserFilter.Writes == 1, "no repeated filter writes");
await filter.Apply(block with { Websites = ["https://example.com/path"] }, manager, default);
Check(filter.Revision is null && WfpBrowserFilter.Addresses.Count == 0, "path blocks never block an entire host");
await filter.Apply(block with { Websites = ["localhost"] }, manager, default);
Check(!WfpBrowserFilter.Allow && WfpBrowserFilter.Addresses.Count == 0, "loopback excluded from block list");
await filter.Apply(AccessSettings.Open, manager, default);
Check(filter.Revision is null && WfpBrowserFilter.Addresses.Count == 0, "release on open");

// Test rule preparation without touching the computer's actual firewall.
namespace Classroom.WebFirewall
{
    internal sealed class FirewallPolicyException(WebPolicyIssue issue) : InvalidOperationException(issue.ToString());
    internal static class BrowserFirewall
    {
        public static string[] FindBrowsers(string? local) => ["test.exe"];
    }
    internal sealed class WfpBrowserFilter : IDisposable
    {
        public static HashSet<IPAddress> Addresses = [];
        public static bool Allow;
        public static int Writes;
        public void Replace(SecurityIdentifier user, string[] apps, bool allow, IPAddress[] addresses)
        {
            Allow = allow;
            Addresses = addresses.ToHashSet();
            Writes++;
        }
        public void Dispose() => Addresses.Clear();
    }
}
