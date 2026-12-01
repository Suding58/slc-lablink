using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Classroom.Client;

public static partial class WindowsPower
{
    public static int Request(DeviceAction action, Uri server, out PowerBlockReason block)
    {
        const int invalidParameter = 87;
        const int notSupported = 50;
        const uint adjustAndQuery = 0x0020 | 0x0008;
        const uint enabled = 0x00000002;
        const uint plannedApplicationMaintenance = 0x80040001;
        block = PowerBlockReason.None;
        if (action is not (DeviceAction.Shutdown or DeviceAction.Restart)) return invalidParameter;
        block = HostBlock(server);
        if (block != PowerBlockReason.None) return notSupported;
        if (!OpenProcessToken(GetCurrentProcess(), adjustAndQuery, out var token)) return Marshal.GetLastPInvokeError();
        using (token)
        {
            if (!LookupPrivilegeValueW(null, "SeShutdownPrivilege", out var id)) return Marshal.GetLastPInvokeError();
            var privilege = new TokenPrivileges { Count = 1, Id = id, Attributes = enabled };
            var length = Marshal.SizeOf<TokenPrivileges>();
            var adjusted = AdjustTokenPrivileges(token, false, ref privilege, length, out var previous, out _);
            var error = Marshal.GetLastPInvokeError();
            if (!adjusted || error != 0) return error;
            try
            {
                // Leave time to acknowledge the request to the room server before Windows ends the session.
                return InitiateSystemShutdownExW(null, null, 5, false, action == DeviceAction.Restart, plannedApplicationMaintenance)
                    ? 0 : Marshal.GetLastPInvokeError();
            }
            finally
            {
                if (previous.Count != 0) AdjustTokenPrivileges(token, false, ref previous, length, out _, out _);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint Low;
        public int High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint Count;
        public Luid Id;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? systemName, string name, out Luid id);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TokenPrivileges privileges, int bufferLength, out TokenPrivileges previous, out int requiredLength);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitiateSystemShutdownExW(string? machine, string? message, uint timeout,
        [MarshalAs(UnmanagedType.Bool)] bool force, [MarshalAs(UnmanagedType.Bool)] bool restart, uint reason);
}
