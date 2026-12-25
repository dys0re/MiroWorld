using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MiroWorld.Windows;

public sealed class GlobalHotkeyManager : NativeWindow, IDisposable
{
    private const int HotkeyId = 1;
    private readonly Action pressed;
    private bool registered;

    public GlobalHotkeyManager(Action pressed, Action<string> log)
    {
        this.pressed = pressed;
        try
        {
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // HWND_MESSAGE
            registered = RegisterHotKey(Handle, HotkeyId, 0x0001 | 0x0002 | 0x4000, (uint)Keys.Space);
            if (!registered)
                log($"Ctrl+Alt+Space registration failed: {new Win32Exception().Message}");
        }
        catch (Win32Exception ex) { log($"Ctrl+Alt+Space registration failed: {ex.Message}"); }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && m.WParam == HotkeyId)
            pressed();
        else
            base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (registered)
        {
            UnregisterHotKey(Handle, HotkeyId);
            registered = false;
        }
        DestroyHandle();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
}
