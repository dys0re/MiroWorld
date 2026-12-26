using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using MiroWorld.Core;

namespace MiroWorld.Windows;

public sealed class WindowEnumerator
{
    public IReadOnlyList<WindowInfo> ListWindows(bool skipCurrentProcess = false)
    {
        var windows = new List<WindowInfo>();
        EnumWindows((hwnd, _) =>
        {
            if (TryGetWindow(hwnd, out var window) && (!skipCurrentProcess || window.Pid != Environment.ProcessId))
                windows.Add(window);
            return true;
        }, 0);
        return windows;
    }

    private static bool TryGetWindow(nint hwnd, out WindowInfo window)
    {
        window = null!;
        if (!TryGetVisibleBounds(hwnd, out var bounds))
            return false;
        var title = new StringBuilder(512);
        if (GetWindowTextW(hwnd, title, title.Capacity) == 0 || string.IsNullOrWhiteSpace(title.ToString()))
            return false;
        if (GetWindowThreadProcessId(hwnd, out var pid) == 0 || pid == 0)
            return false;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            if (process.SessionId != WtsChildSessionService.CurrentSessionId)
                return false;
            window = new WindowInfo(hwnd, title.ToString(), process.ProcessName, (int)pid,
                bounds.Width, bounds.Height, OwnerRole.Agent);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false; // Window/process went away or its identity could not be verified.
        }
    }

    internal static bool TryGetVisibleBounds(nint hwnd, out Rect bounds)
    {
        bounds = default;
        return IsWindowVisible(hwnd) && !IsIconic(hwnd) &&
            (DwmGetWindowAttribute(hwnd, 14, out var cloaked, sizeof(int)) != 0 || cloaked == 0) &&
            GetWindowRect(hwnd, out bounds) && bounds.Width > 0 && bounds.Height > 0;
    }

    public static bool IsWindowVisibleWithBounds(nint hwnd, int pid) =>
        IsWindowAlive(hwnd, pid) && TryGetVisibleBounds(hwnd, out _);

    public static bool IsWindowAlive(nint hwnd, int expectedPid) => IsWindow(hwnd) && IsSameProcess(hwnd, expectedPid);

    public static int GetWindowProcessId(nint hwnd) => GetWindowThreadProcessId(hwnd, out var pid) != 0 ? (int)pid : 0;

    internal static bool IsSameProcess(nint hwnd, int pid) => GetWindowThreadProcessId(hwnd, out var actual) != 0 && actual == pid;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    private delegate bool EnumCallback(nint hwnd, nint state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumCallback callback, nint state);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder title, int capacity);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
}
