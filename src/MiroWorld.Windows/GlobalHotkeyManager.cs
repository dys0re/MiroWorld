using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MiroWorld.Windows;

public sealed class GlobalHotkeyManager : NativeWindow, IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint CtrlAltNoRepeat = 0x0001 | 0x0002 | 0x4000;
    private readonly Dictionary<int, Action> registered = [];
    private readonly Action<string> log;
    private bool disposed;

    public GlobalHotkeyManager(Action<string> log)
    {
        this.log = log;
        try { CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); } // HWND_MESSAGE
        catch (Win32Exception ex) { log($"Hotkey window creation failed: {ex.Message}"); }
    }

    public GlobalHotkeyManager(Action pressed, Action<string> log) : this(log) => Register(1, Keys.Space, pressed);

    public bool Register(int id, Keys key, Action pressed)
    {
        if (disposed || Handle == 0 || registered.ContainsKey(id))
            return false;
        if (!RegisterHotKey(Handle, id, CtrlAltNoRepeat, (uint)key))
        {
            log($"Ctrl+Alt+{key} registration failed: {new Win32Exception().Message}");
            return false;
        }
        registered.Add(id, pressed);
        return true;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg != WmHotkey || !Dispatch((int)m.WParam))
            base.WndProc(ref m);
    }

    internal bool Dispatch(int id)
    {
        if (!registered.TryGetValue(id, out var pressed))
            return false;
        pressed();
        return true;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        foreach (var id in registered.Keys)
            UnregisterHotKey(Handle, id);
        registered.Clear();
        if (Handle != 0)
            DestroyHandle();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
}
