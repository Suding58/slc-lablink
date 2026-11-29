using Microsoft.Win32;

namespace Classroom.Desktop;

internal static class LegacyBrowserRegistration
{
    public static void Remove(string local)
    {
        const string host = "school.classroom_mvp";
        var folder = Path.Combine(local, "ClassroomMvp", "BrowserHost");
        foreach (var (browser, vendor) in new[] { ("Edge", @"Microsoft\Edge"), ("Chrome", @"Google\Chrome") })
        {
            try
            {
                var manifest = Path.Combine(folder, $"host-{browser}.json");
                using var parent = Registry.CurrentUser.OpenSubKey($@"Software\{vendor}\NativeMessagingHosts", writable: true);
                if (parent is null) continue;
                string? registered;
                using (var entry = parent.OpenSubKey(host)) registered = entry?.GetValue("") as string;
                if (string.Equals(registered, manifest, StringComparison.OrdinalIgnoreCase))
                    parent.DeleteSubKey(host, throwOnMissingSubKey: false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException
                or InvalidOperationException) { }
        }
    }
}
