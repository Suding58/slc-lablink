using System.ComponentModel;
using System.Runtime.InteropServices;
using Classroom.Client;

namespace Classroom.Student;

internal sealed class BrowserPolicyRefresh
{
    private readonly RuntimeJournal journal = new("Student", "web-policy-refresh");
    private string? requested;
    private string? failedRevision;
    private long nextAttempt;
    private bool running;

    public async Task Observe(string? written, AccessSettings settings, CancellationToken stop)
    {
        if (running || written is null || written == requested ||
            (written == failedRevision && Environment.TickCount64 < nextAttempt) ||
            !string.Equals(written, BrowserRules.From(settings).Revision, StringComparison.OrdinalIgnoreCase)) return;
        if (requested is null && settings.Web == AccessMode.Open)
        {
            requested = written;
            return;
        }

        running = true;
        try
        {
            var error = await Task.Run(static () => RefreshPolicy(false) ? null : new Win32Exception(Marshal.GetLastWin32Error()), stop);
            if (error is null)
            {
                requested = written;
                failedRevision = null;
                journal.Write("browser_policy_refresh_requested");
            }
            else
            {
                failedRevision = written;
                nextAttempt = Environment.TickCount64 + 30_000;
                journal.Write("browser_policy_refresh_failed", error: error);
            }
        }
        finally { running = false; }
    }

    [DllImport("userenv.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RefreshPolicy([MarshalAs(UnmanagedType.Bool)] bool machine);
}
