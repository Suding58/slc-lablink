using System.Security;
using System.Security.Principal;
using Classroom.Client;
using Microsoft.Win32;

namespace Classroom.WebFirewall;

internal sealed class AccountWebPolicy
{
    private readonly SecurityIdentifier? account;
    private readonly WindowsWebPolicy rules = new(service: true);
    private readonly RuntimeJournal journal = new("Student", "web-policy");
    private int? lastAccountFailure;

    public AccountWebPolicy(string? sid)
    {
        if (string.IsNullOrEmpty(sid)) return;
        try
        {
            var candidate = new SecurityIdentifier(sid);
            if (candidate.Value.StartsWith("S-1-5-21-", StringComparison.Ordinal) ||
                candidate.Value.StartsWith("S-1-12-1-", StringComparison.Ordinal))
                account = candidate;
        }
        catch (ArgumentException) { }
    }

    public bool Configured => account is not null;
    internal SecurityIdentifier? User => account;
    public string? Revision { get; private set; }
    public WebPolicyIssue? Issue { get; private set; }

    public void Apply(AccessSettings settings)
    {
        if (account is null) return;
        Revision = null;
        Issue = null;
        try
        {
            using var hive = Registry.Users.OpenSubKey(account.Value);
            if (hive is null) return;
            if (lastAccountFailure is not null) journal.Write("browser_web_policy_recovered", reason: " ·  ·  · SystemService");
            lastAccountFailure = null;
            // Keep ownership receipts outside the user-writable hive. The service uses them to decide
            // which policy entries it can remove without touching rules set by an administrator.
            rules.Apply(settings, Registry.Users, protectedOwnershipPath: $@"Software\SLC LabLink\WebPolicy\{account.Value}",
                accountPrefix: account.Value);
            Revision = rules.Revision;
            Issue = rules.Issue;
        }
        catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException)
        {
            Revision = BrowserRules.From(settings).Revision;
            Issue = error is IOException ? WebPolicyIssue.BrowserRegistry : WebPolicyIssue.BrowserPermission;
            if (lastAccountFailure != error.HResult)
            {
                lastAccountFailure = error.HResult;
                journal.Write("browser_web_policy_failed", error: error, reason: $" · {Issue} · AccountHive · SystemService");
            }
        }
    }
}
