namespace Classroom.Client;

public enum WebLogSource { Browser, Firewall }
public enum WebLogRead { Ready, Unavailable }
public enum WebLogEvent { Failed, Recovered, Cleared }
public enum WebLogBrowser { Edge, Chrome, Firefox }
public enum WebLogWriter { StudentApp, SystemService }
public enum WebLogStep { Ownership, CheckExisting, AllowList, BlockList, AccountHive }

public sealed record WebLogEntry(DateTimeOffset Time, WebLogEvent Event, WebPolicyIssue? Issue, int? HResult,
    WebLogBrowser? Browser = null, WebLogStep? Step = null, WebLogWriter? Writer = null);

public sealed record WebLogReport(Guid Request, WebLogSource Source, WebLogRead State, WebLogEntry[] Entries)
{
    public const int Limit = 60;

    public bool IsValid() => Request != Guid.Empty && Enum.IsDefined(Source) && Enum.IsDefined(State) &&
        Entries is { Length: <= Limit } && (State == WebLogRead.Ready || Entries.Length == 0) &&
        Entries.All(entry => entry is not null && Enum.IsDefined(entry.Event) &&
            (entry.Issue is null || Enum.IsDefined(entry.Issue.Value)) &&
            (entry.Browser is null || Source == WebLogSource.Browser && Enum.IsDefined(entry.Browser.Value)) &&
            (entry.Step is null || Enum.IsDefined(entry.Step.Value)) &&
            (entry.Writer is null || Enum.IsDefined(entry.Writer.Value)));
}

public sealed record WebLogSnapshot(Guid Request, DateTimeOffset CollectUntil, WebLogReport? Browser, WebLogReport? Firewall);
