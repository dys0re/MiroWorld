using System.Runtime.InteropServices;

namespace MiroWorld.Host;

internal static class HostIme
{
    private const uint IaceDefault = 0x0010, CfsPoint = 0x0002, CfsCandidatePos = 0x0040;
    private const uint NiCompositionStr = 0x0015, CpsCancel = 0x0004;

    internal static void EnsureContext(nint hwnd)
    {
        var himc = ImmGetContext(hwnd);
        if (himc != 0)
        {
            ImmReleaseContext(hwnd, himc);
            return;
        }
        ImmAssociateContextEx(hwnd, 0, IaceDefault);
    }

    internal static void UpdatePosition(nint hwnd, Point? lastClick, Size clientSize, int dpi)
    {
        var anchor = ResolveImeAnchor(lastClick, clientSize, dpi);
        var himc = ImmGetContext(hwnd);
        if (himc == 0)
            return;
        try
        {
            var composition = new CompositionForm { Style = CfsPoint, CurrentPos = new(anchor.X, anchor.Y) };
            var candidateY = OffsetY(anchor.Y, clientSize.Height, dpi, 4);
            var candidate = new CandidateForm { Index = 0, Style = CfsCandidatePos, CurrentPos = new(anchor.X, candidateY) };
            ImmSetCompositionWindow(himc, in composition);
            ImmSetCandidateWindow(himc, in candidate);
        }
        finally { ImmReleaseContext(hwnd, himc); }
    }

    internal static void CancelComposition(nint hwnd)
    {
        var himc = ImmGetContext(hwnd);
        if (himc == 0)
            return;
        try { ImmNotifyIME(himc, NiCompositionStr, CpsCancel, 0); }
        finally { ImmReleaseContext(hwnd, himc); }
    }

    internal static Point ResolveImeAnchor(Point? lastClick, Size clientSize, int dpi)
    {
        if (clientSize.Width <= 0 || clientSize.Height <= 0)
            return Point.Empty;
        var anchor = lastClick is { } click && new Rectangle(Point.Empty, clientSize).Contains(click)
            ? click : new Point(clientSize.Width / 2, clientSize.Height / 3);
        return new Point(anchor.X, OffsetY(anchor.Y, clientSize.Height, dpi, 12));
    }

    private static int OffsetY(int y, int height, int dpi, int offset) =>
        (int)Math.Min(Math.Max(0, height - 1L), y + Math.Max(4, (long)dpi * offset / 96));

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativePoint(int x, int y)
    {
        public readonly int X = x, Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompositionForm
    {
        public uint Style;
        public NativePoint CurrentPos;
        public NativeRect Area;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CandidateForm
    {
        public uint Index, Style;
        public NativePoint CurrentPos;
        public NativeRect Area;
    }

    [DllImport("imm32.dll")] private static extern nint ImmGetContext(nint hwnd);
    [DllImport("imm32.dll")] private static extern bool ImmReleaseContext(nint hwnd, nint himc);
    [DllImport("imm32.dll")] private static extern bool ImmAssociateContextEx(nint hwnd, nint himc, uint flags);
    [DllImport("imm32.dll")] private static extern bool ImmSetCompositionWindow(nint himc, in CompositionForm form);
    [DllImport("imm32.dll")] private static extern bool ImmSetCandidateWindow(nint himc, in CandidateForm form);
    [DllImport("imm32.dll")] private static extern bool ImmNotifyIME(nint himc, uint action, uint index, uint value);
}
