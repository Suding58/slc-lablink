using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Classroom.Client;

public enum AccessMode { Open, AllowOnly, BlockListed, BlockAll }

public sealed record AccessSettings(AccessMode Web, string[] Websites, AccessMode Apps, string[] Applications,
    string[]? AllowedWebsites = null, string[]? BlockedWebsites = null,
    string[]? AllowedApplications = null, string[]? BlockedApplications = null,
    bool? WebEnabled = null, bool? AppsEnabled = null)
{
    public static AccessSettings Open { get; } = new(AccessMode.Open, [], AccessMode.Open, []);

    public bool Enabled(bool web) => web
        ? Web != AccessMode.Open && WebEnabled != false
        : Apps != AccessMode.Open && AppsEnabled != false;

    public AccessSettings Effective()
    {
        var effective = this;
        if (!Enabled(web: true)) effective = effective with { Web = AccessMode.Open, Websites = [] };
        if (!Enabled(web: false)) effective = effective with { Apps = AccessMode.Open, Applications = [] };
        return effective;
    }

    public bool Valid() => Enum.IsDefined(Web) && Enum.IsDefined(Apps) &&
        Websites is not null && Applications is not null &&
        new[] { Websites, AllowedWebsites, BlockedWebsites }.All(entries => ValidList(entries, site => WebPattern(site) is not null)) &&
        new[] { Applications, AllowedApplications, BlockedApplications }.All(entries => ValidList(entries, ValidApp));

    private static bool ValidList(string[]? entries, Func<string, bool> validate) =>
        entries is null || (entries.Length <= 50 && entries.All(validate));

    public string[] WebList(AccessMode mode) => List(mode, Web, Websites, AllowedWebsites, BlockedWebsites);
    public string[] AppList(AccessMode mode) => List(mode, Apps, Applications, AllowedApplications, BlockedApplications);

    private static string[] List(AccessMode mode, AccessMode active, string[] previous, string[]? allowed, string[]? blocked) =>
        mode switch
        {
            AccessMode.AllowOnly => allowed ?? (active == mode ? previous : []),
            AccessMode.BlockListed => blocked ?? (active == mode ? previous : []),
            _ => []
        };

    public AccessSettings ChangeWeb(AccessSettings next)
    {
        var allowed = next.AllowedWebsites ?? (next.Web == AccessMode.AllowOnly ? next.Websites : WebList(AccessMode.AllowOnly));
        var blocked = next.BlockedWebsites ?? (next.Web == AccessMode.BlockListed ? next.Websites : WebList(AccessMode.BlockListed));
        return this with { Web = next.Web, Websites = List(next.Web, next.Web, next.Websites, allowed, blocked),
            AllowedWebsites = allowed, BlockedWebsites = blocked };
    }

    public AccessSettings ChangeApps(AccessSettings next)
    {
        var allowed = next.AllowedApplications ?? (next.Apps == AccessMode.AllowOnly ? next.Applications : AppList(AccessMode.AllowOnly));
        var blocked = next.BlockedApplications ?? (next.Apps == AccessMode.BlockListed ? next.Applications : AppList(AccessMode.BlockListed));
        return this with { Apps = next.Apps, Applications = List(next.Apps, next.Apps, next.Applications, allowed, blocked),
            AllowedApplications = allowed, BlockedApplications = blocked };
    }

    public static bool ValidApp(string? value) => value is { Length: > 0 and <= 100 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or ' ');

    public static Uri? WebUri(string? input) => input is { Length: > 0 and <= 2048 } &&
        !input.Any(char.IsControl) && Uri.TryCreate(input, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host) && string.IsNullOrEmpty(uri.UserInfo)
            ? uri : null;

    public static string? WebPattern(string? input)
    {
        if (input is not { Length: > 0 and <= 350 } || input.Contains('#')) return null;
        input = NormalizeWebEntry(input);
        if (WebUri(input) is { } url)
            return "^" + Regex.Escape(CanonicalRequest(url)) + "$";
        if (Uri.CheckHostName(input) != UriHostNameType.Dns || input.Any(character => character > 127)) return null;
        return "^https?://([^/@]+@)?([a-zA-Z0-9-]+\\.)*" +
            Regex.Escape(input.ToLowerInvariant().TrimEnd('.')) + "\\.?(:[0-9]+)?([/?]|$)";
    }

    public static string NormalizeWebEntry(string entry)
    {
        entry = entry.Trim();
        if (entry.Contains("://", StringComparison.Ordinal))
        {
            if (!entry.Contains('#') && WebUri(entry) is { IsDefaultPort: true, AbsolutePath: "/", Query.Length: 0,
                    HostNameType: UriHostNameType.Dns } root)
                return SiteDomain(root.IdnHost);
            return entry;
        }
        entry = entry.Replace("\\.", ".");
        return Uri.CheckHostName(entry) == UriHostNameType.Dns ? SiteDomain(entry) : entry;
    }

    private static string SiteDomain(string host) =>
        (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host).TrimEnd('.').ToLowerInvariant();

    public static Uri? WebsiteLink(string entry)
    {
        entry = NormalizeWebEntry(entry);
        return WebPattern(entry) is null ? null : WebUri(entry) ?? WebUri("https://" + entry);
    }

    public bool AllowsWeb(Uri uri)
    {
        if (Web is AccessMode.Open or AccessMode.BlockAll) return Web == AccessMode.Open;
        var value = CanonicalRequest(uri);
        return Allows(Web, WebList(Web).Any(entry => WebPattern(entry) is { } pattern &&
            Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(30))));
    }

    public bool AllowsApp(string name) => Allows(Apps, AppList(Apps).Any(entry =>
        string.Equals(AppName(entry), AppName(name), StringComparison.OrdinalIgnoreCase)));

    public string ApplicationRevision()
    {
        var names = AppList(Apps).Select(name => AppName(name).ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{(int)Apps}\n{string.Join('\n', names)}")));
    }

    public static bool Allows(AccessMode mode, bool matches) => mode switch
    {
        AccessMode.Open => true, AccessMode.AllowOnly => matches, AccessMode.BlockListed => !matches, _ => false
    };

    public static string AppName(string name) => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    private static string CanonicalRequest(Uri url) =>
        new UriBuilder(url) { Host = url.IdnHost }.Uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped);
}

public sealed record BrowserRules(AccessMode Mode, string[] Patterns, string? Revision = null)
{
    public static BrowserRules From(AccessSettings settings)
    {
        var patterns = settings.Web is AccessMode.AllowOnly or AccessMode.BlockListed
            ? settings.WebList(settings.Web).Select(AccessSettings.WebPattern).OfType<string>().Distinct().Order(StringComparer.Ordinal).ToArray()
            : [];
        var key = $"{(int)settings.Web}\n{string.Join('\n', patterns)}";
        return new BrowserRules(settings.Web, patterns, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
    }

    public static bool ValidRevision(string? revision) => revision is { Length: 64 } && revision.All(Uri.IsHexDigit);
}
public sealed record DeviceWebStatus(string Device, string Status);
public enum WebPolicyIssue
{
    BrowserManaged, BrowserPermission, BrowserRegistry, FirewallDisabled, FirewallManaged,
    FirewallController, FirewallPermission, FirewallRule, BrowserServiceUnavailable, BrowserAccountNotConfigured,
    FilterDns, FilterBrowser, FilterEngine
}
public sealed record DevicePolicyStatus(string Device, string Web, string Apps, DateTimeOffset? WebExpires = null,
    WebPolicyIssue? WebIssue = null);
public sealed record FirewallReport(bool Applied, bool Failed, bool? RequestedBlock = null, WebPolicyIssue? Issue = null,
    bool BrowserService = false, string? BrowserRevision = null, WebPolicyIssue? BrowserIssue = null,
    string? FilterRevision = null);
public enum DeviceAction
{
    OpenWeb, OpenApp, Shutdown, Restart, Wake, SetVolume, AdjustVolume, SetMute, ReceiveFile, AllowGuest, SetWallpaper, SignOut,
    CloseOpenApps, UpdateProgram, ForceCloseOpenApps, ShowDesktop, DisconnectWindowsSession, LogOffWindowsSession
}
public enum LanUpdateMode { Sequential, Parallel }
public sealed record ActionRequest(string[] Devices, DeviceAction Kind, string? Text = null, int? Value = null,
    LanUpdateMode? UpdateMode = null, string? ExpectedUpdateBuild = null);
public sealed record PolicyRequest(string[] Devices, AccessSettings? Settings = null, bool WebOnly = false,
    bool AppsOnly = false, bool? Enabled = null, int? DurationSeconds = null);
public enum DeliveryRoot { Inbox, Desktop, Documents, Downloads }
public sealed record FileDestination(DeliveryRoot Root, string? Subfolder = null)
{
    public string[]? Parts()
    {
        if (!Enum.IsDefined(Root) || Subfolder?.Length > 200) return null;
        if (string.IsNullOrEmpty(Subfolder)) return [];
        var parts = Subfolder.Split(['/', '\\']);
        return parts.Length <= 8 && parts.All(ManagementLimits.ValidFilename) ? parts : null;
    }
}
public sealed record DeliveryFolder(DeliveryRoot Root, string Path);
public sealed record ManagedProgram(string Id, string Name, string Path, bool StoreApp = false, string? ProcessName = null);
public sealed record StationInventory(DeliveryFolder[] Folders, ManagedProgram[] Programs);
public sealed record DeviceTask(Guid Id, DeviceAction Kind, string? Text, int? Value, FileDestination? Destination = null,
    Guid? WindowsSessionInstance = null, long? FileBytes = null)
{
    public long? TransferBytes() => FileBytes ?? Value;
    public static bool ManagesWindowsSession(DeviceAction kind) =>
        kind is DeviceAction.DisconnectWindowsSession or DeviceAction.LogOffWindowsSession;
}
public sealed record TaskReport(Guid Id, bool Success, string Message);
public sealed record ActionResult(Guid Id, string Device, string Action, string Status, string Detail, DateTimeOffset Time,
    Guid? Batch = null);
public sealed record StationManagement(AccessSettings Settings, DeviceTask[] Tasks, bool Listen, bool InventoryRequested = false,
    WebPolicyLease? WebLease = null, Guid? WebLogRequest = null, bool ServiceWebPolicy = false,
    string? ServiceBrowserWrittenRevision = null);
public sealed record AudioFrame(long Id, int Rate, int Channels, byte[] Data);

public static class ManagementLimits
{
    public const int MaxFileBytes = 10 * 1024 * 1024;
    public const int PreviousTransferLimit = 1024 * 1024 * 1024;
    public static TimeSpan TransferTimeout(long bytes) =>
        TimeSpan.FromSeconds(Math.Clamp(bytes / (1024d * 1024), 1200, TimeSpan.FromDays(7).TotalSeconds));
    public static long FreeTransferBytes(string folder) =>
        Math.Max(0, new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace - 256L * 1024 * 1024);
    public static bool ValidWallpaper(string? name) => ValidFilename(name) &&
        Path.GetExtension(name)?.ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp";

    public static bool ValidFilename(string? name) => name is { Length: > 0 and <= 150 } &&
        !name.Any(character => char.IsControl(character) || "<>:\"/\\|?*".Contains(character)) &&
        !name.EndsWith('.') && !name.EndsWith(' ') &&
        !Regex.IsMatch(name, "^(CON|PRN|AUX|NUL|CONIN\\$|CONOUT\\$|COM[1-9¹²³]|LPT[1-9¹²³])([ .]|$)", RegexOptions.IgnoreCase);
}
