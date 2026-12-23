using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using Classroom.Client;
using Microsoft.Win32.SafeHandles;

namespace Classroom.Student;

internal static class WindowsStudentSession
{
    private const uint CurrentSession = uint.MaxValue;
    private const int WtsConnectState = 8;
    private const int WtsClientProtocolType = 16;
    private const int WtsActive = 0;
    private const int WtsDisconnected = 4;
    private const int RdpProtocol = 2;
    private const int TokenElevationType = 18;
    private const int TokenElevationTypeDefault = 1;
    private static readonly string[] AdministratorProcesses =
        [ProductIdentity.Teacher, ProductIdentity.Server, "Classroom.Teacher", "Classroom.Server"];

    public static bool IsAvailable()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive ||
            !ProcessIdToSessionId((uint)Environment.ProcessId, out uint session) || session == 0) return false;
        uint console = WTSGetActiveConsoleSessionId();
        if (session == console || !IsActiveRemoteSession()) return false;

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            // A UAC-filtered administrator has a limited token even though IsInRole is false.
            if (!GetTokenInformation(identity.AccessToken, TokenElevationType, out int elevation, sizeof(int), out _) ||
                elevation != TokenElevationTypeDefault || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return false;
            return !HasAdministratorProcess(session);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or
            UnauthorizedAccessException or SecurityException)
        { return false; }
    }

    public static string Execute(DeviceAction action)
    {
        if (action is not (DeviceAction.DisconnectWindowsSession or DeviceAction.LogOffWindowsSession))
            throw new InvalidOperationException("ไม่รองรับคำสั่งจัดการเซสชันนี้");
        if (!InteractiveDesktop.IsAvailable() || !IsAvailable())
            throw new InvalidOperationException("คำสั่งนี้ใช้ได้เฉพาะเซสชัน RDP ของผู้ใช้ทั่วไปที่กำลังเชื่อมต่ออยู่");

        const uint logoff = 0;
        const uint plannedApplicationMaintenance = 0x80040001;
        bool disconnect = action == DeviceAction.DisconnectWindowsSession;
        bool accepted = disconnect
            ? WTSDisconnectSession(0, CurrentSession, wait: false)
            : ExitWindowsEx(logoff, plannedApplicationMaintenance);
        if (!accepted)
            throw new InvalidOperationException($"Windows ไม่รับคำสั่งจัดการเซสชัน (รหัส {Marshal.GetLastWin32Error()})");
        return disconnect ? "Windows รับคำสั่งตัดการเชื่อมต่อแล้ว" : "Windows รับคำสั่งออกจากระบบแล้ว";
    }

    private static bool IsActiveRemoteSession() => RemoteState() == WtsActive;

    public static bool IsDisconnected() => RemoteState() == WtsDisconnected;

    private static int? RemoteState()
    {
        if (!WTSQuerySessionInformationW(0, CurrentSession, WtsClientProtocolType, out nint protocol, out int bytes))
            return null;
        try
        {
            if (protocol == 0 || bytes < sizeof(ushort) || Marshal.ReadInt16(protocol) != RdpProtocol) return null;
        }
        finally { WTSFreeMemory(protocol); }

        if (!WTSQuerySessionInformationW(0, CurrentSession, WtsConnectState, out nint state, out bytes))
            return null;
        try { return state != 0 && bytes >= sizeof(int) ? Marshal.ReadInt32(state) : null; }
        finally { WTSFreeMemory(state); }
    }

    private static bool HasAdministratorProcess(uint session)
    {
        foreach (string name in AdministratorProcesses)
        {
            Process[] matches = Process.GetProcessesByName(name);
            try { if (matches.Any(process => process.SessionId == session)) return true; }
            finally { foreach (Process process in matches) process.Dispose(); }
        }
        return false;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, out int information,
        int length, out int returnedLength);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(nint server, uint session, int informationClass, out nint buffer, out int bytes);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern void WTSFreeMemory(nint memory);

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSDisconnectSession(nint server, uint session, [MarshalAs(UnmanagedType.Bool)] bool wait);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ExitWindowsEx(uint flags, uint reason);
}
