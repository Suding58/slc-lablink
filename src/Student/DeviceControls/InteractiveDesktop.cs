using System.Runtime.InteropServices;

namespace Classroom.Student;

internal static class InteractiveDesktop
{
    internal static bool IsAvailable()
    {
        const int receivesInput = 6;
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        return desktop != 0 && GetUserObjectInformationW(desktop, receivesInput, out var value, sizeof(int), out _) && value != 0;
    }

    internal static string Show()
    {
        var type = Type.GetTypeFromProgID("Shell.Application")
            ?? throw new InvalidOperationException("ไม่พบ Windows Explorer สำหรับแสดงเดสก์ท็อป");
        var shell = Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("เปิดคำสั่งแสดงเดสก์ท็อปไม่ได้");
        try
        {
            ((dynamic)shell).MinimizeAll();
            return "สั่งย่อหน้าต่างเพื่อแสดงเดสก์ท็อปแล้ว";
        }
        finally { Marshal.ReleaseComObject(shell); }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetThreadDesktop(uint thread);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, out int value, uint length, out uint required);
}
