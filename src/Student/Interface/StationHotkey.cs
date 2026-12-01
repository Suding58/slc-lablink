using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace Classroom.Student;

internal sealed class StationHotkey : Forms.NativeWindow, IDisposable
{
    private const int HotkeyId = 1;
    private const int HotkeyMessage = 0x0312;
    private const uint ControlAltNoRepeat = 0x4003;
    private readonly Action activate;
    internal bool Registered { get; }

    internal StationHotkey(Forms.Keys key, Action activate)
    {
        this.activate = activate;
        CreateHandle(new Forms.CreateParams { Parent = new IntPtr(-3) });
        Registered = RegisterHotKey(Handle, HotkeyId, ControlAltNoRepeat, (uint)key);
        if (!Registered) Program.Journal.Write("hotkey_unavailable", reason: key.ToString());
    }

    protected override void WndProc(ref Forms.Message message)
    {
        if (message.Msg == HotkeyMessage && message.WParam.ToInt64() == HotkeyId) activate();
        else base.WndProc(ref message);
    }

    public void Dispose()
    {
        if (Handle == IntPtr.Zero) return;
        if (Registered) UnregisterHotKey(Handle, HotkeyId);
        DestroyHandle();
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr handle, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr handle, int id);
}
