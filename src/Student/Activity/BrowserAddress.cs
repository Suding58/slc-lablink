using Classroom.Client;

namespace Classroom.Student;

internal sealed record BrowserAddress(Uri Url, Uri? Alternate)
{
    public string Domain => Url.IdnHost.ToLowerInvariant();

    public bool IsRestricted(AccessSettings settings) =>
        !settings.AllowsWeb(Url) && (Alternate is null || !settings.AllowsWeb(Alternate));

    public static BrowserAddress? Parse(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        var value = address.Trim();
        if (value.Length > 2048 || value.Any(char.IsWhiteSpace)) return null;
        var hasScheme = value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (hasScheme)
            return AccessSettings.WebUri(value) is { IdnHost.Length: > 0 and <= 253 } explicitUrl
                ? new(explicitUrl, null) : null;

        // Browsers may omit the scheme. Require an address-shaped host and
        // check both schemes before presenting a scheme-specific restriction.
        var https = AccessSettings.WebUri("https://" + value);
        if (https?.IdnHost is not { Length: > 0 and <= 253 } host ||
            !host.Contains('.') && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            https.HostNameType != UriHostNameType.IPv6) return null;
        var http = AccessSettings.WebUri("http://" + value);
        return http is null ? null : new(https, http);
    }
}
