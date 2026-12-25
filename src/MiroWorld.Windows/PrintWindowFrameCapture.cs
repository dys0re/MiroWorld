using System.Runtime.InteropServices;
using MiroWorld.Core;

namespace MiroWorld.Windows;

public sealed class PrintWindowFrameCapture : IWindowFrameCapture
{
    private const uint RenderFullContent = 2;

    public bool TryCapture(WindowInfo window, int capacityBytes, ref byte[] scratch, out FrameInfo info)
    {
        info = default;
        var hwnd = (nint)window.Hwnd;
        if (!WindowEnumerator.IsWindowAlive(hwnd, window.Pid) || !WindowEnumerator.TryGetVisibleBounds(hwnd, out var mainRect))
            return false;
        var members = new List<(nint Hwnd, WindowEnumerator.Rect Bounds)>();
        var family = WindowFamilyResolver.Resolve(hwnd, window.Pid, out var active);
        foreach (var member in family)
        {
            if (member == hwnd)
                members.Add((member, mainRect));
            else if (WindowEnumerator.IsWindowAlive(member, window.Pid) && WindowEnumerator.TryGetVisibleBounds(member, out var bounds))
                members.Add((member, bounds));
        }
        if (!members.Exists(member => member.Hwnd == hwnd) ||
            !TryGetFrameLayout(mainRect, members.Select(member => member.Bounds), capacityBytes, out var unionRect, out var frame) ||
            !frame.TryGetByteCount(capacityBytes, out var length))
            return false;
        var dc = CreateCompatibleDC(0);
        if (dc == 0)
            return false;
        try
        {
            var header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(), Width = frame.Width, Height = -frame.Height,
                Planes = 1, BitCount = 32 // Top-down BI_RGB DIB (B, G, R, unused alpha).
            };
            var bitmap = CreateDIBSection(dc, ref header, 0, out var pixels, 0, 0);
            if (bitmap == 0)
                return false;
            try
            {
                var old = SelectObject(dc, bitmap);
                if (old == 0 || old == -1)
                    return false;
                try
                {
                    if (!PatBlt(dc, 0, 0, frame.Width, frame.Height, 0x00000042)) // BLACKNESS, for gaps between members.
                        return false;
                    foreach (var member in members)
                        if (!Overlay(dc, unionRect, member.Hwnd, member.Bounds, window.Pid))
                            return false;
                    if (!WindowEnumerator.IsWindowAlive(hwnd, window.Pid)) return false;
                    GdiFlush();
                    if (scratch.Length < length)
                        scratch = new byte[length];
                    Marshal.Copy(pixels, scratch, 0, length);
                    // BI_RGB does not define the fourth byte; expose opaque BGRA.
                    for (var i = 3; i < length; i += 4)
                        scratch[i] = 255;
                    var overlays = members.Where(member => member.Hwnd != hwnd).Select(member => member.Bounds).ToArray();
                    info = frame with { Caption = WindowCaptionResolver.Resolve(hwnd, window.Pid, mainRect, active, overlays) };
                    return true;
                }
                finally { SelectObject(dc, old); }
            }
            finally { DeleteObject(bitmap); }
        }
        finally { DeleteDC(dc); }
    }

    internal static bool TryGetFrameLayout(WindowEnumerator.Rect mainRect, IEnumerable<WindowEnumerator.Rect> members,
        int capacity, out WindowEnumerator.Rect unionRect, out FrameInfo frame)
    {
        unionRect = mainRect;
        frame = default;
        foreach (var rect in members)
        {
            unionRect.Left = Math.Min(unionRect.Left, rect.Left);
            unionRect.Top = Math.Min(unionRect.Top, rect.Top);
            unionRect.Right = Math.Max(unionRect.Right, rect.Right);
            unionRect.Bottom = Math.Max(unionRect.Bottom, rect.Bottom);
        }
        long width = (long)unionRect.Right - unionRect.Left, height = (long)unionRect.Bottom - unionRect.Top;
        if (width is <= 0 or > int.MaxValue / 4 || height is <= 0 or > int.MaxValue)
            return false;
        frame = new FrameInfo((int)width, (int)height, (int)width * 4, DateTime.UtcNow.Ticks,
            mainRect.Left - unionRect.Left, mainRect.Top - unionRect.Top);
        return frame.TryGetByteCount(capacity, out _);
    }

    private static bool Overlay(nint canvas, WindowEnumerator.Rect unionRect, nint hwnd, WindowEnumerator.Rect rect, int pid)
    {
        if (!WindowEnumerator.IsWindowAlive(hwnd, pid) || !WindowEnumerator.TryGetVisibleBounds(hwnd, out var current) ||
            current.Left != rect.Left || current.Top != rect.Top || current.Right != rect.Right || current.Bottom != rect.Bottom)
            return false;
        var dc = CreateCompatibleDC(0);
        if (dc == 0) return false;
        try
        {
            var header = new BitmapInfoHeader { Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = rect.Width, Height = -rect.Height, Planes = 1, BitCount = 32 };
            var bitmap = CreateDIBSection(dc, ref header, 0, out _, 0, 0);
            if (bitmap == 0) return false;
            try
            {
                var old = SelectObject(dc, bitmap);
                if (old == 0 || old == -1) return false;
                try
                {
                    return PrintWindow(hwnd, dc, RenderFullContent) && WindowEnumerator.IsWindowAlive(hwnd, pid) &&
                        BitBlt(canvas, rect.Left - unionRect.Left, rect.Top - unionRect.Top, rect.Width, rect.Height,
                            dc, 0, 0, 0x00CC0020); // SRCCOPY
                }
                finally { SelectObject(dc, old); }
            }
            finally { DeleteObject(bitmap); }
        }
        finally { DeleteDC(dc); }
    }

    [DllImport("gdi32.dll")] private static extern bool PatBlt(nint dc, int x, int y, int width, int height, uint operation);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint dest, int x, int y, int width, int height,
        nint source, int sourceX, int sourceY, uint operation);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, ImageSize;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader header, uint usage,
        out nint pixels, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
