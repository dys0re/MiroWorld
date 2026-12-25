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
        if (!WindowEnumerator.IsSameProcess(hwnd, window.Pid) || !WindowEnumerator.TryGetVisibleBounds(hwnd, out var rect) ||
            rect.Width > int.MaxValue / 4)
            return false;
        var family = WindowFamilyResolver.Resolve(hwnd, window.Pid);
        if (family.Count == 0) return false;
        var frame = new FrameInfo(rect.Width, rect.Height, rect.Width * 4, DateTime.UtcNow.Ticks);
        if (!frame.TryGetByteCount(capacityBytes, out var length))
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
                    if (!PrintWindow(hwnd, dc, RenderFullContent) || !WindowEnumerator.IsSameProcess(hwnd, window.Pid))
                        return false;
                    foreach (var popup in family.Skip(1))
                        Overlay(dc, rect, popup, window.Pid, capacityBytes);
                    if (!WindowEnumerator.IsSameProcess(hwnd, window.Pid)) return false;
                    GdiFlush();
                    if (scratch.Length < length)
                        scratch = new byte[length];
                    Marshal.Copy(pixels, scratch, 0, length);
                    // BI_RGB does not define the fourth byte; expose opaque BGRA.
                    for (var i = 3; i < length; i += 4)
                        scratch[i] = 255;
                    info = frame;
                    return true;
                }
                finally { SelectObject(dc, old); }
            }
            finally { DeleteObject(bitmap); }
        }
        finally { DeleteDC(dc); }
    }

    private static void Overlay(nint canvas, WindowEnumerator.Rect main, nint hwnd, int pid, int capacity)
    {
        if (!WindowEnumerator.IsSameProcess(hwnd, pid) || !WindowEnumerator.TryGetVisibleBounds(hwnd, out var rect) ||
            rect.Width > capacity / 4 / rect.Height) return;
        int x = Math.Max(main.Left, rect.Left), y = Math.Max(main.Top, rect.Top);
        int right = Math.Min(main.Right, rect.Right), bottom = Math.Min(main.Bottom, rect.Bottom);
        if (right <= x || bottom <= y) return;
        var dc = CreateCompatibleDC(0);
        if (dc == 0) return;
        try
        {
            var header = new BitmapInfoHeader { Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = rect.Width, Height = -rect.Height, Planes = 1, BitCount = 32 };
            var bitmap = CreateDIBSection(dc, ref header, 0, out _, 0, 0);
            if (bitmap == 0) return;
            try
            {
                var old = SelectObject(dc, bitmap);
                if (old == 0 || old == -1) return;
                try
                {
                    if (PrintWindow(hwnd, dc, RenderFullContent) && WindowEnumerator.IsSameProcess(hwnd, pid))
                        BitBlt(canvas, x - main.Left, y - main.Top, right - x, bottom - y,
                            dc, x - rect.Left, y - rect.Top, 0x00CC0020);
                }
                finally { SelectObject(dc, old); }
            }
            finally { DeleteObject(bitmap); }
        }
        finally { DeleteDC(dc); }
    }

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
