using System.Runtime.InteropServices;
using MiroWorld.Core;

namespace MiroWorld.Windows;

public sealed class PrintWindowFrameCapture : IWindowFrameCapture, IProjectionFrameCapture, IDisposable
{
    private const uint RenderFullContent = 2;
    private const uint Blackness = 0x00000042;
    private const uint CursorShowing = 0x00000001;

    public bool TryCapture(WindowInfo window, int capacityBytes, ref byte[] scratch, out FrameInfo info)
    {
        if (!TryRender(window, capacityBytes, out info, out var length)) return false;
        if (scratch.Length < length) scratch = new byte[length];
        Marshal.Copy(output.Pixels, scratch, 0, length);
        return true;
    }

    public unsafe bool TryCapture(WindowInfo window, int capacityBytes, FrameConsumer consume) =>
        TryRender(window, capacityBytes, out var info, out var length) &&
        consume(info, new ReadOnlySpan<byte>((void*)output.Pixels, length));

    private ulong nextContentVersion = 1;

    public FrameWriteResult TryCaptureProjection(WindowInfo window, int capacityBytes, ProjectionFrameConsumer consume)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        RenderFamily(window, capacityBytes, out _, out _, consume, out var result);
        return result;
    }

    private readonly DibSurface canvas = new();
    private readonly Dictionary<nint, MemberSurface> surfaces = new();
    private DibSurface output = null!;
    private bool disposed, wasTranslating;

    private sealed class MemberSurface(int pid) : IDisposable
    {
        public int Pid { get; } = pid;
        public DibSurface Surface { get; } = new();
        public WindowEnumerator.Rect LastBounds;
        public bool HasContent;
        public ulong ContentVersion;
        public byte[]? LastPixels;
        public void Dispose() => Surface.Dispose();
    }

    public void Dispose()
    {
        disposed = true;
        foreach (var entry in surfaces.Values) entry.Dispose();
        surfaces.Clear();
        canvas.Dispose();
    }

    private void Evict(nint hwnd)
    {
        if (surfaces.Remove(hwnd, out var entry)) entry.Dispose();
    }

    internal static bool IsCaptureSizeCompatible(WindowEnumerator.Rect snapshot, WindowEnumerator.Rect current) =>
        snapshot.Width == current.Width && snapshot.Height == current.Height && current.Width > 0 && current.Height > 0;

    private bool TryRender(WindowInfo window, int capacityBytes, out FrameInfo info, out int length)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            return RenderFamily(window, capacityBytes, out info, out length, null, out _);
        }
        finally
        {
            // Overflow DIBs are frame-local; retain the root and at most 31 other members.
            const int cacheLimit = 32;
            if (surfaces.Count > cacheLimit)
                foreach (var member in surfaces.Keys.Where(h => h != (nint)window.Hwnd).Skip(cacheLimit - 1).ToArray())
                    Evict(member);
        }
    }

    private unsafe bool RenderFamily(WindowInfo window, int capacityBytes, out FrameInfo info, out int length,
        ProjectionFrameConsumer? consume, out FrameWriteResult result)
    {
        result = FrameWriteResult.Failed;
        info = default;
        length = 0;
        var hwnd = (nint)window.Hwnd;
        var family = WindowFamilyResolver.Resolve(hwnd, window.Pid, out var active);
        if (consume != null && family.Remove(hwnd)) family.Insert(0, hwnd);
        if (consume != null && family.Count > ProjectionFrameInfo.MaxSurfaces)
            family.RemoveRange(1, family.Count - ProjectionFrameInfo.MaxSurfaces);
        foreach (var (member, entry) in surfaces)
            if (!family.Contains(member) || entry.Pid != window.Pid || !WindowEnumerator.IsWindowAlive(member, window.Pid))
                Evict(member);
        if (!family.Contains(hwnd)) return false;

        var members = new List<(nint Hwnd, WindowEnumerator.Rect Bounds)>(family.Count);
        bool Sample(nint member, out WindowEnumerator.Rect bounds)
        {
            bounds = default;
            if (WindowEnumerator.IsWindowAlive(member, window.Pid) && WindowEnumerator.TryGetVisibleBounds(member, out bounds))
                return true;
            Evict(member);
            return false;
        }

        var isTranslating = WindowFamilyResolver.TryGetFamilyMovingWindow(hwnd, window.Pid, family, out _);
        foreach (var member in family)
        {
            if (!Sample(member, out var bounds)) return false;
            members.Add((member, bounds));
            if (!surfaces.TryGetValue(member, out var entry))
                surfaces.Add(member, new MemberSurface(window.Pid));
            else if (entry.HasContent && IsCaptureSizeCompatible(entry.LastBounds, bounds) &&
                (entry.LastBounds.Left != bounds.Left || entry.LastBounds.Top != bounds.Top))
                isTranslating = true;
        }

        var refresh = wasTranslating && !isTranslating;
        wasTranslating = isTranslating;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (consume != null)
            {
                long remaining = capacityBytes;
                foreach (var (_, bounds) in members)
                {
                    if (bounds.Width <= 0 || bounds.Height <= 0 || bounds.Width > remaining / 4 / bounds.Height)
                        return false;
                    remaining -= 4L * bounds.Width * bounds.Height;
                }
            }
            else if (!TryGetFrameLayout(members[0].Bounds, members.Select(m => m.Bounds), capacityBytes, out _, out _))
                return false;
            foreach (var (member, bounds) in members)
            {
                var entry = surfaces[member];
                if (!refresh && (consume == null || entry.ContentVersion != 0) && (isTranslating || attempt != 0) && entry.HasContent &&
                    IsCaptureSizeCompatible(entry.LastBounds, bounds)) continue;

                var comparable = entry.ContentVersion != 0 && entry.HasContent && IsCaptureSizeCompatible(entry.LastBounds, bounds);
                entry.HasContent = false;
                var surface = entry.Surface;
                if (!surface.Ensure(bounds.Width, bounds.Height) ||
                    !PatBlt(surface.Dc, 0, 0, bounds.Width, bounds.Height, Blackness)) return false;
                var printed = PrintWindow(member, surface.Dc, RenderFullContent);
                if (!Sample(member, out var current) || !printed) return false;
                entry.HasContent = IsCaptureSizeCompatible(bounds, current);
                entry.LastBounds = bounds;
                if (consume != null && entry.HasContent)
                {
                    if (!GdiFlush()) { entry.HasContent = false; return false; }
                    var pixels = new ReadOnlySpan<byte>((void*)surface.Pixels, bounds.Width * bounds.Height * 4);
                    if (!comparable || !pixels.SequenceEqual(entry.LastPixels))
                    {
                        if (entry.LastPixels?.Length != pixels.Length) entry.LastPixels = new byte[pixels.Length];
                        pixels.CopyTo(entry.LastPixels);
                        entry.ContentVersion = ++nextContentVersion;
                    }
                }
                else if (consume == null) entry.ContentVersion = 0;
            }

            var resized = false;
            for (var i = 0; i < members.Count; i++)
            {
                var member = members[i].Hwnd;
                if (!Sample(member, out var current)) return false;
                var entry = surfaces[member];
                entry.HasContent &= IsCaptureSizeCompatible(entry.LastBounds, current);
                resized |= !entry.HasContent;
                entry.LastBounds = current;
                members[i] = (member, current);
            }
            if (!resized) break;
            if (attempt != 0) return false;
            refresh = false;
        }

        var mainRect = surfaces[hwnd].LastBounds;
        var overlays = members.Where(m => m.Hwnd != hwnd).Select(m => m.Bounds).ToArray();
        if (consume != null)
        {
            Span<CapturedSurface> captured = stackalloc CapturedSurface[members.Count];
            for (var i = 0; i < members.Count; i++)
            {
                var (member, bounds) = members[i];
                var entry = surfaces[member];
                captured[i] = new(member, bounds.Left - mainRect.Left, bounds.Top - mainRect.Top,
                    bounds.Width, bounds.Height, bounds.Width * 4, entry.Surface.Pixels, entry.ContentVersion);
            }
            var caption = WindowCaptionResolver.Resolve(hwnd, window.Pid, mainRect, active, overlays);
            result = consume(DateTime.UtcNow.Ticks, caption, captured, SampleCursor(mainRect, members));
            return result != FrameWriteResult.Failed;
        }
        if (!TryGetFrameLayout(mainRect, members.Select(m => m.Bounds), capacityBytes, out var unionRect, out var frame) ||
            !frame.TryGetByteCount(capacityBytes, out length)) return false;
        RegionRect Relative(WindowEnumerator.Rect rect) => new(rect.Left - unionRect.Left, rect.Top - unionRect.Top,
            rect.Width, rect.Height);
        var regions = NormalizeRegions([Relative(mainRect), .. overlays.Select(Relative)]);
        if (regions is null) return false;

        // The sole member's DIB doubles as the output and stays cached for the first drag frame.
        output = surfaces[hwnd].Surface;
        if (members.Count > 1 || isTranslating)
        {
            output = canvas;
            if (!canvas.Ensure(frame.Width, frame.Height) || !PatBlt(canvas.Dc, 0, 0, frame.Width, frame.Height, Blackness))
                return false;
            foreach (var (member, bounds) in members)
                if (!BitBlt(canvas.Dc, bounds.Left - unionRect.Left, bounds.Top - unionRect.Top, bounds.Width, bounds.Height,
                    surfaces[member].Surface.Dc, 0, 0, 0x00CC0020)) return false; // SRCCOPY
        }
        if (!GdiFlush()) return false;
        info = frame with { Regions = regions, Caption = WindowCaptionResolver.Resolve(hwnd, window.Pid, mainRect, active, overlays) };
        return true;
    }

    private static CursorOverlay SampleCursor(WindowEnumerator.Rect root,
        List<(nint Hwnd, WindowEnumerator.Rect Bounds)> members)
    {
        var info = new CursorInfo { Size = (uint)Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info) || (info.Flags & CursorShowing) == 0) return default;

        var visible = false;
        foreach (var (_, bounds) in members)
        {
            if (info.X < bounds.Left || info.X >= bounds.Right || info.Y < bounds.Top || info.Y >= bounds.Bottom)
                continue;
            visible = true;
            break;
        }
        return new(info.X - root.Left, info.Y - root.Top, visible);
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

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public uint Size, Flags;
        public nint Cursor;
        public int X, Y;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader header, uint usage,
        out nint pixels, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
