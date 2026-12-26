using System.Runtime.InteropServices;
using System.Text;
using MiroWorld.Core;

namespace MiroWorld.Windows;

internal static class WindowFamilyResolver
{
    private const uint MenuFlags = 0x4 | 0x8 | 0x10;
    private const uint MoveSizeFlag = 0x0002; // GUI_INMOVESIZE

    internal static bool IsFamilyMember(nint root, int pid, uint tid, nint candidate, int candidatePid,
        uint candidateTid, bool owned, string className, bool threadBelongs = true) =>
        root != 0 && candidate != 0 && pid > 0 && pid == candidatePid &&
        (candidate == root || owned || (threadBelongs && tid != 0 && candidateTid == tid &&
            className is "#32768" or "ComboLBox"));

    internal static bool IsLiveFamilyMember(nint root, int pid, nint candidate)
    {
        if (candidate == 0 || !WindowEnumerator.IsSameProcess(candidate, pid)) return false;
        if (candidate == root) return true;
        var owner = GetWindow(candidate, 4); // GW_OWNER
        if (owner != 0) return OwnedBy(owner, root, pid);

        var tid = GetWindowThreadProcessId(root, out var actual);
        if (actual != pid || tid != GetWindowThreadProcessId(candidate, out _) || !TryInfo(tid, out var info) ||
            !OwnedBy(GetAncestor(info.MenuOwner != 0 ? info.MenuOwner : info.Active, 2), root, pid)) return false;
        var name = new StringBuilder(256);
        return GetClassNameW(candidate, name, name.Capacity) != 0 && name.ToString() is "#32768" or "ComboLBox";
    }

    internal static bool AllowsMenuOrCapture(InputEventKind kind) => kind is
        InputEventKind.MouseDown or InputEventKind.MouseUp or InputEventKind.MouseMove or
        InputEventKind.Click or InputEventKind.DoubleClick or InputEventKind.MouseWheel or InputEventKind.MouseHWheel;

    internal static bool IsInputTargetEligible(InputEventKind kind, bool isForegroundInFamily, bool hasFamilyMenuOrCapture) =>
        isForegroundInFamily || (AllowsMenuOrCapture(kind) && hasFamilyMenuOrCapture);

    internal static bool TryGetFamilyMovingWindow(nint root, int pid, IReadOnlyList<nint> family, out nint moving)
    {
        moving = 0;
        foreach (var tid in FamilyThreads(root, pid, family))
        {
            if (TryInfo(tid, out var info) && (info.Flags & MoveSizeFlag) != 0 && info.MoveSize != 0 &&
                family.Contains(GetAncestor(info.MoveSize, 2)))
            {
                moving = info.MoveSize;
                return true;
            }
        }
        return false;
    }

    private static IEnumerable<uint> FamilyThreads(nint root, int pid, IReadOnlyList<nint> family) =>
        family.Append(root).Select(hwnd =>
        {
            var tid = GetWindowThreadProcessId(hwnd, out var actual);
            return actual == pid ? tid : 0;
        }).Distinct();

    internal static bool HasFamilyMenuOrCapture(nint root, int pid, IReadOnlyList<nint> family, out bool inMenuOrCapture)
    {
        inMenuOrCapture = false;
        foreach (var tid in FamilyThreads(root, pid, family))
        {
            if (!TryInfo(tid, out var info)) continue;
            if (IsLiveFamilyCaptureOrMoveSize(root, pid, info))
            {
                inMenuOrCapture = true;
                return true;
            }
            if ((info.Flags & MenuFlags) == 0 && info.Capture == 0) continue;
            inMenuOrCapture = true;
            if ((info.Flags & MenuFlags) != 0 && IsLiveFamilyMember(root, pid, GetAncestor(info.MenuOwner != 0 ? info.MenuOwner : info.Active, 2)))
                return true;
        }
        return false;
    }

    internal static bool HasLiveFamilyCaptureOrMoveSize(nint root, int pid)
    {
        var rootTid = GetWindowThreadProcessId(root, out var actual);
        if (rootTid == 0 || actual != pid) return false;
        if (TryInfo(rootTid, out var info) && IsLiveFamilyCaptureOrMoveSize(root, pid, info)) return true;

        var foreground = GetForegroundWindow();
        if (!IsLiveFamilyMember(root, pid, foreground)) return false;
        var foregroundTid = GetWindowThreadProcessId(foreground, out actual);
        return foregroundTid != rootTid && actual == pid && TryInfo(foregroundTid, out info) &&
            IsLiveFamilyCaptureOrMoveSize(root, pid, info);
    }

    private static bool IsLiveFamilyCaptureOrMoveSize(nint root, int pid, GuiInfo info) =>
        (info.Capture != 0 && IsLiveFamilyMember(root, pid, GetAncestor(info.Capture, 2))) ||
        ((info.Flags & MoveSizeFlag) != 0 && info.MoveSize != 0 &&
            IsLiveFamilyMember(root, pid, GetAncestor(info.MoveSize, 2)));

    private static bool TryInfo(uint tid, out GuiInfo info)
    {
        info = new GuiInfo { Size = Marshal.SizeOf<GuiInfo>() };
        return tid != 0 && GetGUIThreadInfo(tid, ref info);
    }

    private static bool OwnedBy(nint hwnd, nint root, int pid)
    {
        for (var i = 0; i < 64 && hwnd != 0 && WindowEnumerator.IsSameProcess(hwnd, pid); i++)
        {
            if (hwnd == root) return true;
            hwnd = GetWindow(hwnd, 4); // GW_OWNER
        }
        return false;
    }

    internal static List<nint> Resolve(nint root, int pid) => Resolve(root, pid, out _);

    internal static List<nint> Resolve(nint root, int pid, out bool hasActiveMenuOrPopup)
    {
        hasActiveMenuOrPopup = false;
        List<nint> family = [];
        var tid = GetWindowThreadProcessId(root, out var actual);
        if (tid == 0 || actual != pid || !WindowEnumerator.TryGetVisibleBounds(root, out _)) return family;
        var hasInfo = TryInfo(tid, out var info);
        var context = hasInfo && OwnedBy(GetAncestor(
            info.MenuOwner != 0 ? info.MenuOwner : info.Active, 2), root, pid);
        var name = new StringBuilder(256);
        EnumWindows((hwnd, state) =>
        {
            if (hwnd == root)
            {
                family.Add(hwnd);
                return true;
            }
            var thread = GetWindowThreadProcessId(hwnd, out var process);
            if (process != pid || !WindowEnumerator.TryGetVisibleBounds(hwnd, out _)) return true;
            var owner = GetWindow(hwnd, 4);
            var owned = OwnedBy(owner, root, pid);
            if (!owned && (owner != 0 || !context || thread != tid || GetClassNameW(hwnd, name, name.Capacity) == 0))
                return true;
            if (IsFamilyMember(root, pid, tid, hwnd, (int)process, thread, owned, name.ToString(), context))
                family.Add(hwnd);
            return true;
        }, 0);
        hasActiveMenuOrPopup = !hasInfo || (info.Flags & MenuFlags) != 0 ||
            (info.Active != root && family.Contains(info.Active));
        family.Reverse();
        return family;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        public int Size;
        public uint Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public WindowEnumerator.Rect CaretRect;
    }

    private delegate bool Callback(nint hwnd, nint state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Callback callback, nint state);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint tid, ref GuiInfo info);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder name, int length);
}
