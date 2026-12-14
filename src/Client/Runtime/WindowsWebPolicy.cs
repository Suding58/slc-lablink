using System.Text.Json;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using Microsoft.Win32;

namespace Classroom.Client;

[SupportedOSPlatform("windows")]
public sealed class WindowsWebPolicy(bool service = false) : IDisposable
{
    private sealed record Target(string Name, string Root, string Deny, string Allow, bool Firefox = false);
    private sealed record Lists(string[] Deny, string[] Allow);
    private sealed record Transition(Lists Previous, Lists Next);
    private sealed class ManagedPolicyException : IOException { }
    private const string Ownership = @"Software\ClassroomMvp\WebPolicy";
    private static readonly Lists Empty = new([], []);
    private static readonly Target[] Targets =
    [
        new("edge", @"Software\Policies\Microsoft\Edge", "URLBlocklist", "URLAllowlist"),
        new("chrome", @"Software\Policies\Google\Chrome", "URLBlocklist", "URLAllowlist"),
        new("firefox", @"Software\Policies\Mozilla\Firefox\WebsiteFilter", "Block", "Exceptions", true)
    ];
    private string? applied;
    private long retryAt;
    private readonly RuntimeJournal journal = new("Student", "web-policy");
    private readonly Dictionary<string, (WebPolicyIssue Issue, int HResult, WebLogStep Step)> failures = [];
    public bool Failed => Issue is not null;
    public WebPolicyIssue? Issue { get; private set; }
    public bool Prepared => applied is not null;
    public string? Revision => applied;

    public void Apply(AccessSettings policy, RegistryKey? account = null, RegistryKey? machine = null,
        string? protectedOwnershipPath = null, string? accountPrefix = null)
    {
        var revision = BrowserRules.From(policy).Revision;
        if (applied == revision && Environment.TickCount64 < retryAt) return;
        Issue = null;
        var user = account ?? Registry.CurrentUser;
        machine ??= Registry.LocalMachine;
        var ownershipRoot = protectedOwnershipPath is null ? user : machine;
        var ownershipPath = protectedOwnershipPath ?? Ownership;
        foreach (var target in Targets)
        {
            var desired = Build(policy, target.Firefox);
            var step = WebLogStep.Ownership;
            try
            {
                Update(user, machine, ownershipRoot, ownershipPath, target, desired, accountPrefix, next => step = next);
                if (failures.Remove(target.Name))
                    journal.Write(policy.Web == AccessMode.Open ? "browser_web_policy_cleared" : "browser_web_policy_recovered",
                        reason: $"{target.Name} ·  ·  · {Writer}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or JsonException)
            {
                var issue = error switch
                {
                    ManagedPolicyException => WebPolicyIssue.BrowserManaged,
                    UnauthorizedAccessException or System.Security.SecurityException => WebPolicyIssue.BrowserPermission,
                    _ => WebPolicyIssue.BrowserRegistry
                };
                Issue ??= issue;
                var failure = (issue, error.HResult, step);
                if (failures.GetValueOrDefault(target.Name) != failure)
                {
                    failures[target.Name] = failure;
                    journal.Write("browser_web_policy_failed", error: error, reason: $"{target.Name} · {issue} · {step} · {Writer}");
                }
            }
        }
        applied = revision;
        retryAt = Environment.TickCount64 + (Failed ? 5_000 : 30_000);
    }

    private WebLogWriter Writer => service ? WebLogWriter.SystemService : WebLogWriter.StudentApp;

    private static Lists Build(AccessSettings policy, bool firefox)
    {
        var urls = policy.WebList(policy.Web).Select(entry => Format(entry, firefox)).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var all = firefox ? new[] { "*://*/*" } : new[] { "http://*", "https://*" };
        // Allow only the notice route. Each Windows session binds its own loopback port.
        string[] notice = firefox ? [] : ["http://127.0.0.1/slc/blocked/"];
        return policy.Web switch
        {
            AccessMode.AllowOnly => new(all, [.. notice, .. urls]),
            AccessMode.BlockListed => new(urls, notice),
            AccessMode.BlockAll => new(all, notice),
            _ => Empty
        };
    }

    private static string? Format(string entry, bool firefox)
    {
        if (AccessSettings.WebPattern(entry) is null) return null;
        entry = AccessSettings.NormalizeWebEntry(entry);
        if (AccessSettings.WebUri(entry) is not { } url)
        {
            return firefox ? $"*://*.{entry}/*" : entry;
        }
        var host = url.HostNameType == UriHostNameType.IPv6 ? $"[{url.IdnHost}]" : url.IdnHost;
        if (firefox)
            return url.IsDefaultPort ? $"{url.Scheme}://{host}{url.PathAndQuery}" : null;
        var port = url.IsDefaultPort ? "" : $":{url.Port}";
        var query = url.Query.Length == 0 ? "" : "@" + url.Query[1..];
        var exact = url.HostNameType == UriHostNameType.Dns ? "." : "";
        return $"{url.Scheme}://{exact}{host}{port}{url.AbsolutePath}{query}";
    }

    private static void Update(RegistryKey user, RegistryKey machine, RegistryKey ownershipRoot, string ownershipPath,
        Target target, Lists desired, string? accountPrefix, Action<WebLogStep> mark)
    {
        using var existingOwnership = ownershipRoot.OpenSubKey(ownershipPath);
        if (existingOwnership is null && IsEmpty(desired)) return;
        using var ownership = OpenValuesForWrite(ownershipRoot, ownershipPath, create: !IsEmpty(desired));
        if (ownership is null) return;
        var existing = ownership.GetValue(target.Name) is string marker ? JsonSerializer.Deserialize<Transition>(marker) : null;
        if (existing is null && IsEmpty(desired)) return;
        var policyRoot = target.Root;
        var userRoot = accountPrefix is null ? policyRoot : accountPrefix + "\\" + policyRoot;
        var deny = userRoot + "\\" + target.Deny;
        var allow = userRoot + "\\" + target.Allow;
        var previous = existing ?? new Transition(Empty, Empty);
        mark(WebLogStep.CheckExisting);
        var permitted = MatchesOwned(user, deny, previous.Previous.Deny, previous.Next.Deny) &&
            MatchesOwned(user, allow, previous.Previous.Allow, previous.Next.Allow);
        if (!permitted)
            throw new ManagedPolicyException();
        if (!IsEmpty(desired) && (HasValues(machine, policyRoot + "\\" + target.Deny) ||
            HasValues(machine, policyRoot + "\\" + target.Allow)))
        {
            if (existing is not null) Clear();
            throw new ManagedPolicyException();
        }
        if (IsEmpty(desired)) { Clear(); return; }
        if (existing is not null && previous.Next.Deny.SequenceEqual(desired.Deny) && previous.Next.Allow.SequenceEqual(desired.Allow) &&
            ReadValues(user, deny).Count == desired.Deny.Length && ReadValues(user, allow).Count == desired.Allow.Length) return;
        mark(WebLogStep.Ownership);
        ownership.SetValue(target.Name, JsonSerializer.Serialize(new Transition(previous.Next, desired)));
        mark(WebLogStep.AllowList);
        Write(user, allow, desired.Allow);
        mark(WebLogStep.BlockList);
        Write(user, deny, desired.Deny);
        mark(WebLogStep.Ownership);
        ownership.SetValue(target.Name, JsonSerializer.Serialize(new Transition(desired, desired)));

        void Clear()
        {
            mark(WebLogStep.BlockList);
            Write(user, deny, []);
            mark(WebLogStep.AllowList);
            Write(user, allow, []);
            mark(WebLogStep.Ownership);
            ownership.DeleteValue(target.Name, false);
        }
    }

    private static bool IsEmpty(Lists lists) => lists.Deny.Length == 0 && lists.Allow.Length == 0;

    private static bool HasValues(RegistryKey parent, string path)
    {
        using var key = parent.OpenSubKey(path);
        return key is not null && (key.ValueCount > 0 || key.SubKeyCount > 0);
    }

    private static Dictionary<string, string?> ReadValues(RegistryKey user, string path)
    {
        using var key = user.OpenSubKey(path);
        if (key is null) return [];
        if (key.SubKeyCount != 0) throw new ManagedPolicyException();
        return key.GetValueNames().ToDictionary(name => name, name => key.GetValue(name) as string);
    }

    private static bool MatchesOwned(RegistryKey user, string path, string[] previous, string[] next) => ReadValues(user, path).All(value =>
        int.TryParse(value.Key, out var index) && index > 0 && value.Key == index.ToString() &&
        (index <= previous.Length && previous[index - 1] == value.Value ||
         index <= next.Length && next[index - 1] == value.Value));

    private static void Write(RegistryKey user, string path, string[] entries)
    {
        using var read = user.OpenSubKey(path);
        if (read is null && entries.Length == 0) return;
        if (read?.ValueCount == entries.Length && entries.Select((value, index) =>
            string.Equals(read.GetValue((index + 1).ToString()) as string, value, StringComparison.Ordinal)).All(matches => matches))
            return;
        using var key = OpenValuesForWrite(user, path, create: entries.Length > 0);
        if (key is null) return;
        var names = entries.Select((_, index) => (index + 1).ToString()).ToHashSet();
        for (int index = 0; index < entries.Length; index++)
            key.SetValue((index + 1).ToString(), entries[index], RegistryValueKind.String);
        foreach (var name in key.GetValueNames())
            if (!names.Contains(name)) key.DeleteValue(name, false);
    }

    private static RegistryKey? OpenValuesForWrite(RegistryKey root, string path, bool create) =>
        root.OpenSubKey(path, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.QueryValues | RegistryRights.SetValue)
        ?? (create ? root.CreateSubKey(path) : null);

    public void Dispose()
    {
        retryAt = 0;
        Apply(AccessSettings.Open);
    }
}
