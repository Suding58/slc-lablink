using System.Text.Json;
using Classroom.Client;
using Microsoft.Win32;

namespace Classroom.Student;

internal sealed class WindowsWebPolicy(RegistryKey user, RegistryKey machine) : IDisposable
{
    private sealed record Target(string Name, string Root, string Deny, string Allow, bool Firefox = false);
    private sealed record Lists(string[] Deny, string[] Allow);
    private sealed record Transition(Lists Previous, Lists Next);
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
    public WindowsWebPolicy() : this(Registry.CurrentUser, Registry.LocalMachine) { }
    public bool Failed { get; private set; }
    public bool Prepared => applied is not null;
    public string? Revision => applied;

    public void Apply(AccessSettings policy)
    {
        var revision = BrowserRules.From(policy).Revision;
        if (applied == revision && (!Failed || Environment.TickCount64 < retryAt)) return;
        Failed = false;
        foreach (var target in Targets)
        {
            var desired = Build(policy, target.Firefox);
            try { Update(target, desired); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or JsonException)
            {
                Failed = true;
            }
        }
        applied = revision;
        retryAt = Environment.TickCount64 + 5_000;
    }

    private static Lists Build(AccessSettings policy, bool firefox)
    {
        var urls = policy.WebList(policy.Web).Select(entry => Format(entry, firefox)).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var all = firefox ? new[] { "*://*/*" } : new[] { "http://*", "https://*" };
        return policy.Web switch
        {
            AccessMode.AllowOnly => new(all, urls),
            AccessMode.BlockListed => new(urls, []),
            AccessMode.BlockAll => new(all, []),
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

    private void Update(Target target, Lists desired)
    {
        using var ownership = IsEmpty(desired) ? user.OpenSubKey(Ownership, writable: true) : user.CreateSubKey(Ownership);
        if (ownership is null) return;
        var existing = ownership.GetValue(target.Name) is string marker ? JsonSerializer.Deserialize<Transition>(marker) : null;
        if (existing is null && IsEmpty(desired)) return;
        var deny = target.Root + "\\" + target.Deny;
        var allow = target.Root + "\\" + target.Allow;
        var previous = existing ?? new Transition(Empty, Empty);
        var permitted = MatchesOwned(deny, previous.Previous.Deny, previous.Next.Deny) &&
            MatchesOwned(allow, previous.Previous.Allow, previous.Next.Allow);
        if (!permitted)
            throw new IOException("A browser administrator has configured these rules.");
        if (!IsEmpty(desired) && (HasValues(machine, deny) || HasValues(machine, allow)))
        {
            if (existing is not null) Clear();
            throw new IOException("A machine-wide browser policy owns these rules.");
        }
        if (IsEmpty(desired)) { Clear(); return; }
        if (existing is not null && previous.Next.Deny.SequenceEqual(desired.Deny) && previous.Next.Allow.SequenceEqual(desired.Allow) &&
            ReadValues(deny).Count == desired.Deny.Length && ReadValues(allow).Count == desired.Allow.Length) return;
        ownership.SetValue(target.Name, JsonSerializer.Serialize(new Transition(previous.Next, desired)));
        Write(allow, desired.Allow);
        Write(deny, desired.Deny);
        ownership.SetValue(target.Name, JsonSerializer.Serialize(new Transition(desired, desired)));

        void Clear()
        {
            Write(deny, []);
            Write(allow, []);
            ownership.DeleteValue(target.Name, false);
        }
    }

    private static bool IsEmpty(Lists lists) => lists.Deny.Length == 0 && lists.Allow.Length == 0;

    private static bool HasValues(RegistryKey parent, string path)
    {
        using var key = parent.OpenSubKey(path);
        return key is not null && (key.ValueCount > 0 || key.SubKeyCount > 0);
    }

    private Dictionary<string, string?> ReadValues(string path)
    {
        using var key = user.OpenSubKey(path);
        if (key is null) return [];
        if (key.SubKeyCount != 0) throw new IOException("The browser policy contains administrator-managed keys.");
        return key.GetValueNames().ToDictionary(name => name, name => key.GetValue(name) as string);
    }

    private bool MatchesOwned(string path, string[] previous, string[] next) => ReadValues(path).All(value =>
        int.TryParse(value.Key, out var index) && index > 0 && value.Key == index.ToString() &&
        (index <= previous.Length && previous[index - 1] == value.Value ||
         index <= next.Length && next[index - 1] == value.Value));

    private void Write(string path, string[] entries)
    {
        using var key = entries.Length == 0 ? user.OpenSubKey(path, writable: true) : user.CreateSubKey(path);
        if (key is null) return;
        var names = entries.Select((_, index) => (index + 1).ToString()).ToHashSet();
        for (int index = 0; index < entries.Length; index++)
            key.SetValue((index + 1).ToString(), entries[index], RegistryValueKind.String);
        foreach (var name in key.GetValueNames())
            if (!names.Contains(name)) key.DeleteValue(name, false);
    }

    public void Dispose()
    {
        retryAt = 0;
        Apply(AccessSettings.Open);
    }
}
