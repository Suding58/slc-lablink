using Classroom.Client;

namespace Classroom.Server;

partial class Management
{
    private readonly Dictionary<string, WebLogSnapshot> webLogs = new(StringComparer.Ordinal);

    public IResult RequestWebLog(string device)
    {
        if (!room.Desks().Any(desk => desk.Id == device && desk.Online && desk.Management))
            return Results.NotFound();
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var expired in webLogs.Where(log => log.Value.CollectUntil.AddMinutes(2) <= now).Select(log => log.Key).ToArray())
                webLogs.Remove(expired);
            if (webLogs.TryGetValue(device, out var current) && current.CollectUntil > now &&
                (current.Browser is null || current.Firewall is null))
                return Results.Ok(current);
            var snapshot = new WebLogSnapshot(Guid.NewGuid(), now.AddSeconds(15), null, null);
            webLogs[device] = snapshot;
            return Results.Ok(snapshot);
        }
    }

    public IResult ReadWebLog(string device, Guid request)
    {
        lock (gate)
            return webLogs.TryGetValue(device, out var current) && current.Request == request &&
                current.CollectUntil.AddMinutes(2) > DateTimeOffset.UtcNow
                ? Results.Ok(current) : Results.NotFound();
    }

    private Guid? PendingWebLog(string device, WebLogSource source) =>
        webLogs.TryGetValue(device, out var current) && current.CollectUntil > DateTimeOffset.UtcNow &&
        (source == WebLogSource.Browser ? current.Browser : current.Firewall) is null ? current.Request : null;

    public IResult ReportWebLog(string device, WebLogReport report)
    {
        if (!report.IsValid()) return Results.BadRequest();
        lock (gate)
        {
            if (PendingWebLog(device, report.Source) != report.Request)
                return Results.NotFound();
            var current = webLogs[device];
            webLogs[device] = report.Source == WebLogSource.Browser
                ? current with { Browser = report } : current with { Firewall = report };
            return Results.NoContent();
        }
    }
}
