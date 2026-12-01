using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Classroom.Client;

public static partial class WindowsPower
{
    private const uint NoConsoleSession = uint.MaxValue;
    private const int WtsUserName = 5;

    public static PowerBlockReason HostBlock(Uri server)
    {
        if (!OperatingSystem.IsWindows()) return PowerBlockReason.UnverifiedHost;
        if (server.IsLoopback || server.IdnHost.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) || HasAdministratorInstallation())
            return PowerBlockReason.SharedHost;

        if (IPAddress.TryParse(server.DnsSafeHost, out var address))
        {
            try
            {
                address = NormalizeAddress(address);
                if (NetworkInterface.GetAllNetworkInterfaces().Any(adapter => adapter.GetIPProperties().UnicastAddresses
                    .Any(item => NormalizeAddress(item.Address).Equals(address)))) return PowerBlockReason.SharedHost;
            }
            catch (NetworkInformationException) { return PowerBlockReason.UnverifiedHost; }
        }

        var console = WTSGetActiveConsoleSessionId();
        if (console == NoConsoleSession || !ProcessIdToSessionId((uint)Environment.ProcessId, out var current))
            return PowerBlockReason.UnverifiedHost;
        if (current != 0 && current != console) return PowerBlockReason.SharedHost;

        return CheckOtherSessions(console);
    }

    private static bool HasAdministratorInstallation()
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return programs.Length > 0 && (File.Exists(Path.Combine(programs, ProductIdentity.Name, "teacher.json")) ||
            File.Exists(Path.Combine(programs, "Classroom Control", "teacher.json")));
    }

    private static IPAddress NormalizeAddress(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static PowerBlockReason CheckOtherSessions(uint console)
    {
        if (!WTSEnumerateSessionsW(0, 0, 1, out var sessions, out int count)) return PowerBlockReason.UnverifiedHost;
        try
        {
            int size = Marshal.SizeOf<SessionInfo>();
            for (int index = 0; index < count; index++)
            {
                var session = Marshal.PtrToStructure<SessionInfo>(sessions + index * size);
                if (session.Id == 0 || session.Id == console || session.State is > ConnectState.Idle) continue;
                if (!WTSQuerySessionInformationW(0, session.Id, WtsUserName, out var name, out int bytes))
                    return PowerBlockReason.UnverifiedHost;
                try
                {
                    if (name != 0 && bytes >= sizeof(char) && Marshal.ReadInt16(name) != 0) return PowerBlockReason.SharedHost;
                }
                finally { WTSFreeMemory(name); }
            }
            return PowerBlockReason.None;
        }
        finally { WTSFreeMemory(sessions); }
    }

    private enum ConnectState
    {
        Active, Connected, ConnectQuery, Shadow, Disconnected, Idle, Listen, Reset, Down, Init
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionInfo
    {
        public uint Id;
        public nint Name;
        public ConnectState State;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnumerateSessionsW(nint server, int reserved, int version, out nint sessions, out int count);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(nint server, uint session, int infoClass, out nint buffer, out int bytes);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern void WTSFreeMemory(nint memory);
}
