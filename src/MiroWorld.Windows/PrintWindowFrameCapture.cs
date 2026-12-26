using System.Runtime.InteropServices;
using MiroWorld.Core;

namespace MiroWorld.Windows;

public sealed class PrintWindowFrameCapture : IWindowFrameCapture, IDisposable
{
    private const uint RenderFullContent = 2;
    private const uint Blackness = 0x00000042;

    public bool TryCapture(WindowInfo window, int capacityBytes, ref byte[] scratch, out FrameInfo info)
    {
        if (!TryRender(window, capacityBytes, out info, out var length)) return false;
        if (scratch.Length < length) scratch = new byte[length];
        Marshal.Copy(canvas.Pixels, scratch, 0, length);
        return true;
    }

    public unsafe bool TryCapture(WindowInfo window, int capacityBytes, FrameConsumer consume) =>
        TryRender(window, capacityBytes, out var info, out var length) &&
        consume(info, new ReadOnlySpan<byte>((void*)canvas.Pixels, length));

    private readonly DibSurface canvas = new(), overlay = new();
    private bool disposed;

    public void Dispose()
    {
        disposed = true;
        overlay.Dispose();
        canvas.Dispose();
    }

    private bool TryRender(WindowInfo window, int capacityBytes, out FrameInfo info, out int length)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        info = default;
        length = 0;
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
            !frame.TryGetByteCount(capacityBytes, out length))
            return false;
        RegionRect Relative(WindowEnumerator.Rect rect) => new(rect.Left - unionRect.Left, rect.Top - unionRect.Top,
            rect.Width, rect.Height);
        var overlays = members.Where(member => member.Hwnd != hwnd).Select(member => member.Bounds).ToArray();
        var regions = NormalizeRegions([Relative(mainRect), .. overlays.Select(Relative)]);
        if (regions is null || !canvas.Ensure(frame.Width, frame.Height)) return false;

        if (!PatBlt(canvas.Dc, 0, 0, frame.Width, frame.Height, Blackness)) return false;

        if (members.Count == 1 && members[0].Hwnd == hwnd)
        {
            if (!PrintWindow(hwnd, canvas.Dc, RenderFullContent)) return false;
        }
        else
        {
            foreach (var member in members)
                if (!Overlay(canvas.Dc, unionRect, member.Hwnd, member.Bounds, window.Pid)) return false;
        }
        if (!GdiFlush() || !WindowEnumerator.IsWindowAlive(hwnd, window.Pid)) return false;
        info = frame with { Regions = regions, Caption = WindowCaptionResolver.Resolve(hwnd, window.Pid, mainRect, active, overlays) };
        return true;
    }

    internal static RegionRect[]? NormalizeRegions(RegionRect[] regions)
    {
        if (regions.Length <= FrameInfo.MaxRegionRects) return regions;
        var unique = regions.Distinct().ToArray();
        var result = unique.Where((r, index) => index == 0 || !unique.Any(o => o != r &&
            o.X <= r.X && o.Y <= r.Y && (long)o.X + o.Width >= (long)r.X + r.Width &&
            (long)o.Y + o.Height >= (long)r.Y + r.Height)).ToArray();
        return result.Length <= FrameInfo.MaxRegionRects ? result : null;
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

    private bool Overlay(nint canvas, WindowEnumerator.Rect unionRect, nint hwnd, WindowEnumerator.Rect rect, int pid)
    {
        if (!WindowEnumerator.IsWindowAlive(hwnd, pid) || !WindowEnumerator.TryGetVisibleBounds(hwnd, out var current) ||
            current.Left != rect.Left || current.Top != rect.Top || current.Right != rect.Right || current.Bottom != rect.Bottom)
            return false;
        return overlay.Ensure(rect.Width, rect.Height) &&
            PatBlt(overlay.Dc, 0, 0, rect.Width, rect.Height, Blackness) &&
            PrintWindow(hwnd, overlay.Dc, RenderFullContent) &&
            WindowEnumerator.IsWindowAlive(hwnd, pid) &&
            BitBlt(canvas, rect.Left - unionRect.Left, rect.Top - unionRect.Top, rect.Width, rect.Height,
                overlay.Dc, 0, 0, 0x00CC0020); // SRCCOPY
    }

    private sealed class DibSurface : IDisposable
    {
        public nint Dc { get; private set; }
        public nint Pixels { get; private set; }
        private nint bitmap, original;
        private int width, height;

        public bool Ensure(int w, int h)
        {
            if (bitmap != 0 && width == w && height == h) return true;
            if (Dc == 0) Dc = CreateCompatibleDC(0);
            if (Dc == 0) return false;
            var header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(), Width = w, Height = -h, Planes = 1, BitCount = 32
            };
            var next = CreateDIBSection(Dc, ref header, 0, out var pixels, 0, 0);
            if (next == 0) return false;
            var previous = SelectObject(Dc, next);
            if (previous == 0 || previous == -1)
            {
                DeleteObject(next);
                return false;
            }
            if (bitmap == 0) original = previous;
            else DeleteObject(bitmap);
            bitmap = next;
            Pixels = pixels;
            width = w;
            height = h;
            return true;
        }

        public void Dispose()
        {
            if (Dc == 0) return;
            if (bitmap != 0)
            {
                SelectObject(Dc, original);
                DeleteObject(bitmap);
            }
            DeleteDC(Dc);
            Dc = bitmap = Pixels = 0;
        }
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
