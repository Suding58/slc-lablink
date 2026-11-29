using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Classroom.Student;

internal sealed class BrowserDomains
{
    private static readonly HashSet<string> AddressIds = new(StringComparer.OrdinalIgnoreCase)
        { "addressEditBox", "addressEdit", "urlbar-input" };
    private static readonly HashSet<string> AddressNames = new(StringComparer.OrdinalIgnoreCase)
        { "Address and search bar", "Search or enter address", "แถบที่อยู่และการค้นหา", "ค้นหาหรือป้อนที่อยู่" };
    private AutomationElement? field;
    private nint window;
    private long retryAt;

    internal static bool Supported(string? process) => process is "chrome" or "msedge" or "firefox";

    internal string? Read(nint handle)
    {
        if (handle == 0) return null;
        if (window != handle) { field = null; window = handle; retryAt = 0; }
        try
        {
            if (field is null && Environment.TickCount64 >= retryAt)
            {
                retryAt = Environment.TickCount64 + 12_000;
                var limit = 100;
                field = AddressBar(AutomationElement.FromHandle(handle), 0, ref limit);
            }
            if (field is null || field.Current.HasKeyboardFocus ||
                !field.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)) return null;
            return Domain(((ValuePattern)pattern).Current.Value);
        }
        catch (Exception error) when (error is COMException or ElementNotAvailableException or InvalidOperationException
            or ArgumentException or UnauthorizedAccessException)
        {
            field = null;
            retryAt = Environment.TickCount64 + 2_000;
            return null;
        }
    }

    private static AutomationElement? AddressBar(AutomationElement node, int depth, ref int limit)
    {
        if (--limit < 0 || depth > 8 || node.Current.ControlType == ControlType.Document) return null;
        if (node.Current.ControlType == ControlType.Edit && !node.Current.IsPassword &&
            (AddressIds.Contains(node.Current.AutomationId) || AddressNames.Contains(node.Current.Name))) return node;
        var walker = TreeWalker.ControlViewWalker;
        for (var child = walker.GetFirstChild(node); child is not null && limit > 0; child = walker.GetNextSibling(child))
            if (AddressBar(child, depth + 1, ref limit) is { } address) return address;
        return null;
    }

    internal static string? Domain(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        var value = address.Trim();
        if (value.Length > 2048 || value.Any(char.IsWhiteSpace)) return null;
        var separator = value.IndexOf("://", StringComparison.Ordinal);
        if (separator < 0)
        {
            var host = value.Split('/','?','#')[0];
            if (!host.Contains('.') && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                !host.StartsWith('[')) return null;
            value = "https://" + value;
        }
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
            string.IsNullOrEmpty(uri.UserInfo) && uri.IdnHost is { Length: > 0 and <= 253 } domain
            ? domain.ToLowerInvariant() : null;
    }
}
