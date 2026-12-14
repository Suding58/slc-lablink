using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Classroom.Client;

public static class WebLogReader
{
    private const int TailBytes = 32 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record JournalLine(DateTimeOffset Time, [property: JsonPropertyName("event")] string Event,
        int? HResult, string? Reason);

    public static WebLogReport Read(Guid request, WebLogSource source, WebLogWriter? writer = null)
    {
        var file = source == WebLogSource.Browser ? "web-policy" : "web-firewall";
        var path = Path.Combine(new RuntimeJournal("Student", file).Folder, file + ".jsonl");
        try
        {
            var current = ReadTail(path, source);
            var entries = current.Length >= WebLogReport.Limit
                ? current : ReadTail(path + ".old", source).Concat(current).ToArray();
            return new(request, source, WebLogRead.Ready, entries.TakeLast(WebLogReport.Limit)
                .Select(entry => entry with { Writer = entry.Writer ?? writer }).ToArray());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(request, source, WebLogRead.Unavailable, []);
        }
    }

    private static WebLogEntry[] ReadTail(string path, WebLogSource source)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var size = (int)Math.Min(file.Length, TailBytes);
            var start = file.Seek(-size, SeekOrigin.End);
            var bytes = new byte[size];
            int read = file.ReadAtLeast(bytes, size, false);
            var lines = Encoding.UTF8.GetString(bytes, 0, read).Split('\n');
            return lines.Skip(start == 0 ? 0 : 1).Select(line => Parse(line.TrimStart('\uFEFF'), source))
                .OfType<WebLogEntry>().TakeLast(WebLogReport.Limit).ToArray();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return []; }
    }

    private static WebLogEntry? Parse(string line, WebLogSource source)
    {
        if (line.Length == 0 || line.Length > 2048) return null;
        JournalLine? entry;
        try { entry = JsonSerializer.Deserialize<JournalLine>(line, Json); }
        catch (JsonException) { return null; }
        if (entry is null || entry.Time == default) return null;
        var prefix = source == WebLogSource.Browser ? "browser_web_policy_" : "firewall_web_policy_";
        var kind = entry.Event == prefix + "failed" ? WebLogEvent.Failed :
            entry.Event == prefix + "recovered" ? WebLogEvent.Recovered :
            entry.Event == prefix + "cleared" ? WebLogEvent.Cleared : (WebLogEvent?)null;
        if (kind is null) return null;
        var parts = entry.Reason?.Split(" · ", 4);
        WebLogBrowser? browser = source == WebLogSource.Browser && parts?.Length > 0 &&
            Enum.TryParse<WebLogBrowser>(parts[0], true, out var parsedBrowser) && Enum.IsDefined(parsedBrowser)
            ? parsedBrowser : null;
        var issue = parts is { Length: > 1 } ? parts[1] : parts?.FirstOrDefault();
        return new(entry.Time, kind.Value,
            Enum.TryParse<WebPolicyIssue>(issue, out var parsedIssue) && Enum.IsDefined(parsedIssue) ? parsedIssue : null,
            entry.HResult, browser,
            parts is { Length: > 2 } && Enum.TryParse<WebLogStep>(parts[2], out var step) && Enum.IsDefined(step) ? step : null,
            parts is { Length: > 3 } && Enum.TryParse<WebLogWriter>(parts[3], out var writer) && Enum.IsDefined(writer) ? writer : null);
    }
}
