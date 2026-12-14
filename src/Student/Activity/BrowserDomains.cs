using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using Classroom.Client;

namespace Classroom.Student;

internal sealed class BrowserDomains
{
    private static readonly HashSet<string> AddressIds = new(StringComparer.OrdinalIgnoreCase)
        { "addressEditBox", "addressEdit", "urlbar-input", "address-field", "addressInput", "omnibox", "address-bar" };
    private static readonly HashSet<string> AddressNames = new(StringComparer.OrdinalIgnoreCase)
        { "Address and search bar", "Search or enter address", "แถบที่อยู่และการค้นหา", "ค้นหาหรือป้อนที่อยู่",
          "Address bar", "Search or enter web address", "แถบที่อยู่", "ค้นหาหรือป้อนที่อยู่เว็บ",
          "แถบที่อยู่และแถบค้นหา", "แถบที่อยู่และค้นหา", "แถบที่อยู่และแถบการค้นหา", "Search or enter URL" };
    private AutomationElement? field;
    private AutomationElement? document;
    private nint window;
    private long retryAt;
    private long nextRedirect;

    internal static bool Supported(string? process) => process?.ToLowerInvariant() is "chrome" or "msedge" or "firefox";

    internal static bool BlockAllTarget(string? process) => Supported(process) ||
        process?.ToLowerInvariant() is "brave" or "vivaldi" or "opera";

    internal static bool CanNavigate(string? process) => process?.ToLowerInvariant() is "chrome" or "msedge";

    // Only navigate the foreground browser's own address bar, never page controls,
    // the clipboard or the global keyboard queue. The only target is our local site.
    internal bool TryRedirect(nint handle, BrowserAddress address, AccessSettings policy,
        BlockNoticeSite site, Func<bool> stillCurrent)
    {
        if (handle == 0 || handle != window || field is not { } bar || Environment.TickCount64 < nextRedirect ||
            site.IsNotice(address) || !address.IsRestricted(policy)) return false;
        bool Active() => ForegroundEvents.ForegroundWindow() == handle &&
            System.Windows.Forms.Control.ModifierKeys == Keys.None && stillCurrent();
        bool Matches(string text) => BrowserAddress.Parse(text) is { } current &&
            (current.Url == address.Url || current.Url == address.Alternate || current.Alternate == address.Url);
        try
        {
            var name = new StringBuilder(64);
            if (!Active() || !CanNavigate(ForegroundEvents.Current()) || GetClassName(handle, name, name.Capacity) == 0 ||
                name.ToString() != "Chrome_WidgetWin_1" || bar.Current.HasKeyboardFocus || bar.Current.IsOffscreen ||
                !bar.Current.IsEnabled ||
                bar.Current.ProcessId != AutomationElement.FromHandle(handle).Current.ProcessId ||
                !bar.TryGetCurrentPattern(ValuePattern.Pattern, out var value) || value is not ValuePattern edit ||
                edit.Current.IsReadOnly || !Matches(edit.Current.Value) || !Active() || bar.Current.HasKeyboardFocus)
                return false;
            var target = site.Address(address.Domain).AbsoluteUri;
            nextRedirect = Environment.TickCount64 + 800;
            bar.SetFocus();
            if (!SpinWait.SpinUntil(() => bar.Current.HasKeyboardFocus, 120) ||
                !Matches(edit.Current.Value) || !Active()) return false;
            edit.SetValue(target);
            if (!SpinWait.SpinUntil(() => edit.Current.Value == target, 120) ||
                !bar.Current.HasKeyboardFocus || !Active()) return false;

            // Chromium's native omnibox implements ValuePattern but not InvokePattern.
            const int enter = 13;
            if (!PostMessage(handle, 0x0100, enter, 0x001c0001)) return false;
            PostMessage(handle, 0x0101, enter, unchecked((int)0xc01c0001));
            return true;
        }
        catch (Exception error) when (error is COMException or ElementNotAvailableException
            or InvalidOperationException or ArgumentException or UnauthorizedAccessException or System.TimeoutException)
        {
            field = document = null;
            return false;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint handle, StringBuilder name, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(nint handle, int message, nint key, nint flags);

    internal BrowserAddress? Read(nint handle, BrowserAddress? lastCommitted = null, bool filtering = false)
    {
        if (handle == 0) return null;
        if (window != handle) { field = document = null; window = handle; retryAt = 0; }
        try
        {
            if (field is null && Environment.TickCount64 >= retryAt)
            {
                retryAt = Environment.TickCount64 + 2_000;
                var limit = 260;
                document = null;
                field = AddressBar(AutomationElement.FromHandle(handle), 0, ref limit, filtering);
            }
            // Don't inspect the user's search text or dismiss the cover while typing.
            var typing = field is not null && field.Current.HasKeyboardFocus;
            if (field is not null && !typing && field.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
            {
                var address = BrowserAddress.Parse(((ValuePattern)pattern).Current.Value);
                if (!filtering || address is { Alternate: null }) return address;
                // A scheme-less address can match both HTTP and HTTPS. Resolve it
                // only if the current document agrees with the address bar.
                if (address != null)
                {
                    var committed = DocumentAddress();
                    return committed != null && (committed.Url == address.Url || committed.Url == address.Alternate)
                        ? committed : address;
                }
            }
            // Some error pages and full-screen windows expose only a top-level
            // document URL. Never traverse the page or read an in-page edit box.
            if (filtering && DocumentAddress() is { } current) return current;
            if (filtering && !typing) field = null;
            return typing ? lastCommitted : null;
        }
        catch (Exception error) when (error is COMException or ElementNotAvailableException or InvalidOperationException
            or ArgumentException or UnauthorizedAccessException or System.TimeoutException)
        {
            field = document = null;
            retryAt = Environment.TickCount64 + 300;
            return lastCommitted;
        }
    }

    private BrowserAddress? DocumentAddress()
    {
        if (document is null || document.Current.IsOffscreen ||
            !document.TryGetCurrentPattern(ValuePattern.Pattern, out var value)) return null;
        var url = ((ValuePattern)value).Current.Value;
        return AccessSettings.WebUri(url) is not null ? BrowserAddress.Parse(url) : null;
    }

    private AutomationElement? AddressBar(AutomationElement node, int depth, ref int limit, bool filtering)
    {
        if (--limit < 0 || depth > 12) return null;
        if (node.Current.ControlType == ControlType.Document)
        {
            if (!node.Current.IsOffscreen) document ??= node;
            return null;
        }
        if (node.Current.ControlType == ControlType.Edit && !node.Current.IsPassword &&
            (AddressIds.Contains(node.Current.AutomationId) || AddressNames.Contains(node.Current.Name))) return node;
        var walker = TreeWalker.ControlViewWalker;
        AutomationElement? found = null;
        for (var child = walker.GetFirstChild(node); child is not null && limit > 0; child = walker.GetNextSibling(child))
        {
            var candidate = AddressBar(child, depth + 1, ref limit, filtering);
            found ??= candidate;
            if (found is not null && (!filtering || document is not null)) break;
        }
        return found;
    }
}
