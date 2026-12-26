using System.Runtime.InteropServices;
using MiroWorld.Core;

namespace MiroWorld.Windows;

// Only the child agent constructs this injector. The host verifies the WTS child
// session and the pipe peer before it can submit any of these operations.
public sealed class ChildWindowInputInjector(int parentSessionId) : IWindowInputInjector
{
    private readonly int sessionId = WtsChildSessionService.CurrentSessionId;
    private const uint MouseMoveAbsolute = 0xC001; // MOVE | VIRTUALDESK | ABSOLUTE
    private const uint KeyUp = 0x0002;
    private const uint Unicode = 0x0004;
    private const uint ExtendedKey = 0x0001;
    private const int SwRestore = 9;

    public bool TryActivateWindow(WindowInfo window, out string error) => TryPrepare(window, allowActivation: true, out _, out error);

    public bool TrySendInput(WindowInfo window, WindowInputEvent input, out string error)
    {
        if (!input.IsValid())
            return Fail("Invalid input event.", out error);
        IReadOnlyList<nint>? family = null;
        if (!TryPrepare(window, CanInitiateActivation(input.Kind), out var hwnd, out error, input.Kind, ref family))
            return false;

        List<NativeInput> events = [];
        switch (input.Kind)
        {
            case InputEventKind.KeyDown:
            case InputEventKind.KeyUp:
                events.Add(Key(input.VirtualKey, 0, KeyFlags(input.VirtualKey) | (input.Kind == InputEventKind.KeyUp ? KeyUp : 0)));
                break;
            case InputEventKind.KeyChord:
                if ((input.Modifiers & KeyModifiers.Ctrl) != 0) events.Add(Key(0x11, 0, 0));
                if ((input.Modifiers & KeyModifiers.Shift) != 0) events.Add(Key(0x10, 0, 0));
                if ((input.Modifiers & KeyModifiers.Alt) != 0) events.Add(Key(0x12, 0, 0));
                events.Add(Key(input.VirtualKey, 0, KeyFlags(input.VirtualKey)));
                events.Add(Key(input.VirtualKey, 0, KeyFlags(input.VirtualKey) | KeyUp));
                if ((input.Modifiers & KeyModifiers.Alt) != 0) events.Add(Key(0x12, 0, KeyUp));
                if ((input.Modifiers & KeyModifiers.Shift) != 0) events.Add(Key(0x10, 0, KeyUp));
                if ((input.Modifiers & KeyModifiers.Ctrl) != 0) events.Add(Key(0x11, 0, KeyUp));
                break;
            case InputEventKind.TextInput:
                foreach (var codeUnit in input.Text!)
                {
                    events.Add(Key(0, codeUnit, Unicode));
                    events.Add(Key(0, codeUnit, Unicode | KeyUp));
                }
                break;
            default:
                if (!WindowEnumerator.TryGetVisibleBounds(hwnd, out var rect))
                    return Fail("Cannot read the target window bounds.", out error);
                long x = (long)rect.Left + ResolveCoordinate(input.X, input.NormX, rect.Width);
                long y = (long)rect.Top + ResolveCoordinate(input.Y, input.NormY, rect.Height);
                int left = GetSystemMetrics(76), top = GetSystemMetrics(77);
                int width = GetSystemMetrics(78), height = GetSystemMetrics(79);
                var offWindowAllowed = AllowsOffWindowPointer(input.Kind,
                    input.Kind is InputEventKind.MouseMove or InputEventKind.MouseUp &&
                    WindowFamilyResolver.HasLiveFamilyCaptureOrMoveSize(hwnd, window.Pid));
                if (!TryResolveDesktopPoint(x, y, left, top, width, height, clampToDesktop: offWindowAllowed, out var rx, out var ry))
                    return Fail("The target point is not on the visible target window.", out error);
                var hit = WindowFromPoint(new Point { X = rx, Y = ry });
                if (!offWindowAllowed && (hit == 0 || !WindowEnumerator.IsSameProcess(hit, window.Pid) ||
                    !WindowFamilyResolver.IsLiveFamilyMember(hwnd, window.Pid, GetAncestor(hit, 2))))
                    return Fail("The target point is not on the visible target window.", out error);
                if (!SetCursorPos(rx, ry))
                    return Fail($"SetCursorPos failed (Win32 {Marshal.GetLastWin32Error()}).", out error);

                AddMouseInputs(events, input, ToAbsolute(rx - left, width), ToAbsolute(ry - top, height));
                break;
        }
        var batch = events.ToArray();
        if (!IsTargetEligible(hwnd, window.Pid, input.Kind, ref family, out _))
            return Fail("Target foreground changed before input could be sent.", out error);
        return SendInput((uint)batch.Length, batch, Marshal.SizeOf<NativeInput>()) == batch.Length
            || Fail($"SendInput did not insert the full batch (Win32 {Marshal.GetLastWin32Error()}).", out error);
    }

    internal static bool TryResolveDesktopPoint(long x, long y, int left, int top, int width, int height,
        bool clampToDesktop, out int resolvedX, out int resolvedY)
    {
        resolvedX = resolvedY = 0;
        if (width <= 0 || height <= 0)
            return false;

        long maxX = (long)left + width - 1, maxY = (long)top + height - 1;
        if (x < left || x > maxX || y < top || y > maxY)
        {
            if (!clampToDesktop)
                return false;
            x = Math.Clamp(x, left, maxX);
            y = Math.Clamp(y, top, maxY);
        }
        if (x is < int.MinValue or > int.MaxValue || y is < int.MinValue or > int.MaxValue)
            return false;
        resolvedX = (int)x;
        resolvedY = (int)y;
        return true;
    }

    public bool TryResizeWindow(WindowInfo window, int width, int height, out string error)
    {
        if (width is < 160 or > 3840 || height is < 120 or > 2160)
            return Fail("Window size is out of range.", out error);
        if (!TryPrepare(window, allowActivation: false, out var hwnd, out error))
            return false;
        return SetWindowPos(hwnd, 0, 0, 0, width, height, 0x0016) // NOMOVE | NOZORDER | NOACTIVATE
            || Fail($"SetWindowPos failed (Win32 {Marshal.GetLastWin32Error()}).", out error);
    }

    private bool TryPrepare(WindowInfo window, bool allowActivation, out nint hwnd, out string error)
    {
        IReadOnlyList<nint>? family = null;
        return TryPrepare(window, allowActivation, out hwnd, out error, null, ref family);
    }

    internal static bool IsProcessInSession(int pid, int session) => pid > 0 &&
        ProcessIdToSessionId((uint)pid, out var targetSession) && targetSession == session;

    [DllImport("kernel32.dll")] private static extern bool ProcessIdToSessionId(uint pid, out uint session);

    private bool TryPrepare(WindowInfo window, bool allowActivation, out nint hwnd, out string error, InputEventKind? kind, ref IReadOnlyList<nint>? family)
    {
        hwnd = (nint)window.Hwnd;
        if (parentSessionId <= 0 || sessionId <= 0 || sessionId == parentSessionId || sessionId == WTSGetActiveConsoleSessionId())
            return Fail("Native input is restricted to the child session.", out error);
        if (!IsProcessInSession(window.Pid, sessionId) || !WindowEnumerator.IsSameProcess(hwnd, window.Pid))
            return Fail("Target window identity changed.", out error);
        error = string.Empty;
        if (IsTargetEligible(hwnd, window.Pid, kind, ref family, out var inMenuOrCapture))
            return true;
        if (!allowActivation || inMenuOrCapture)
            return Fail("Target window family is not foreground.", out error);
        if (IsIconic(hwnd))
            ShowWindow(hwnd, SwRestore);

        var curTid = GetCurrentThreadId();
        var fgHwnd = GetForegroundWindow();
        var fgTid = fgHwnd != 0 ? GetWindowThreadProcessId(fgHwnd, out _) : 0;
        var targetTid = GetWindowThreadProcessId(hwnd, out _);
        var attachedForeground = false;
        var attachedTarget = false;
        try
        {
            if (fgTid != 0 && fgTid != curTid)
                attachedForeground = AttachThreadInput(curTid, fgTid, true);
            if (targetTid != 0 && targetTid != curTid && targetTid != fgTid)
                attachedTarget = AttachThreadInput(curTid, targetTid, true);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTarget)
                AttachThreadInput(curTid, targetTid, false);
            if (attachedForeground)
                AttachThreadInput(curTid, fgTid, false);
        }
        if (!IsFamilyForeground(hwnd, window.Pid))
            return Fail("Could not activate the target window: it is not the verified foreground window.", out error);
        error = string.Empty;
        return true;
    }

    private static bool IsTargetEligible(nint hwnd, int pid, InputEventKind? kind, ref IReadOnlyList<nint>? family, out bool inMenuOrCapture)
    {
        inMenuOrCapture = false;
        var foreground = IsFamilyForeground(hwnd, pid);
        var hasMenuOrCapture = !foreground && (kind is null || WindowFamilyResolver.AllowsMenuOrCapture(kind.Value)) &&
            WindowFamilyResolver.HasFamilyMenuOrCapture(hwnd, pid, family ??= WindowFamilyResolver.Resolve(hwnd, pid), out inMenuOrCapture);
        return kind is { } inputKind
            ? WindowFamilyResolver.IsInputTargetEligible(inputKind, foreground, hasMenuOrCapture)
            : foreground || hasMenuOrCapture;
    }

    private static bool IsFamilyForeground(nint hwnd, int pid)
    {
        if (!WindowEnumerator.IsWindowAlive(hwnd, pid))
            return false;
        var foreground = GetForegroundWindow();
        return WindowFamilyResolver.IsLiveFamilyMember(hwnd, pid, foreground) &&
            GetForegroundWindow() == foreground;
    }

    private static uint KeyFlags(ushort key) =>
        key is >= 0x21 and <= 0x2E or 0x6F or 0x90 or 0xA3 or 0xA5 or 0x5B or 0x5C or 0x5D ? ExtendedKey : 0;

    internal static bool CanInitiateActivation(InputEventKind kind) =>
        kind is InputEventKind.MouseDown or InputEventKind.Click or InputEventKind.DoubleClick;

    internal static bool AllowsOffWindowPointer(InputEventKind kind, bool hasLiveFamilyCaptureOrMoveSize) =>
        (kind is InputEventKind.MouseMove or InputEventKind.MouseUp) && hasLiveFamilyCaptureOrMoveSize;

    private static bool Fail(string message, out string error) { error = message; return false; }
    internal static int ResolveCoordinate(int? pixel, double? norm, int length) => pixel is { } p
        ? p
        : (int)Math.Round(Math.Clamp(norm ?? 0.5, 0, 1) * (length - 1));
    internal static bool IsOwnedTargetHit(nint targetHwnd, nint rootHwnd, nint rootOwnerHwnd, bool samePid) =>
        samePid && (rootHwnd == targetHwnd || rootOwnerHwnd == targetHwnd);

    internal static int ToAbsolute(int offset, int size) =>
        size <= 1 ? 0 : (int)Math.Clamp(Math.Round(offset * 65535.0 / (size - 1)), 0, 65535);

    internal static void AddMouseInputs(List<NativeInput> events, WindowInputEvent input, int absX, int absY)
    {
        var (down, up) = input.Button switch
        {
            MouseButtonKind.Right => (0x0008u, 0x0010u),
            MouseButtonKind.Middle => (0x0020u, 0x0040u),
            _ => (0x0002u, 0x0004u)
        };
        if (input.Kind == InputEventKind.MouseMove)
            events.Add(Mouse(0, absX, absY));
        if (input.Kind is InputEventKind.MouseDown or InputEventKind.Click or InputEventKind.DoubleClick)
            events.Add(Mouse(down, absX, absY));
        if (input.Kind is InputEventKind.MouseUp or InputEventKind.Click or InputEventKind.DoubleClick)
            events.Add(Mouse(up, absX, absY));
        if (input.Kind == InputEventKind.DoubleClick)
        {
            events.Add(Mouse(down, absX, absY));
            events.Add(Mouse(up, absX, absY));
        }
        if (input.Kind == InputEventKind.MouseWheel)
            events.Add(Mouse(0x0800, absX, absY, unchecked((uint)input.WheelDelta)));
        if (input.Kind == InputEventKind.MouseHWheel)
            events.Add(Mouse(0x1000, absX, absY, unchecked((uint)input.WheelDelta)));
    }

    // RDP needs the absolute position on each action packet, not just on a preceding move.
    private static NativeInput Mouse(uint flags, int x, int y, uint data = 0) => new()
    {
        Data = new InputUnion { Mouse = new MouseInput { X = x, Y = y, Data = data, Flags = MouseMoveAbsolute | flags } }
    };
    private static NativeInput Key(ushort vk, ushort scan, uint flags) => new()
    {
        Type = 1, Data = new InputUnion { Key = new KeyboardInput { Vk = vk, Scan = scan, Flags = flags } }
    };

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] internal struct NativeInput { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)] internal struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Key;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint Extra;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct KeyboardInput
    {
        public ushort Vk, Scan;
        public uint Flags, Time;
        public nuint Extra;
    }

    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint currentThread, uint targetThread, bool attach);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
