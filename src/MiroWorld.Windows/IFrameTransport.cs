namespace MiroWorld.Windows;

public readonly record struct CaptionDragRect(int X, int Y, int Width, int Height)
{
    public bool IsValid => Width > 0 && Height > 0;
}

public enum FrameWriteResult { Published, Unchanged, Failed }

public readonly record struct RegionRect(int X, int Y, int Width, int Height)
{
    internal bool Fits(int width, int height) => X >= 0 && Y >= 0 && Width > 0 && Height > 0 &&
        (long)X + Width <= width && (long)Y + Height <= height;
}

public readonly record struct FrameInfo(int Width, int Height, int Stride, long TimestampTicks,
    int AnchorOffsetX = 0, int AnchorOffsetY = 0, CaptionDragRect Caption = default, RegionRect[]? Regions = null)
{
    public const int MaxRegionRects = 16;
    public static bool RegionsEqual(RegionRect[]? a, RegionRect[]? b) => a.AsSpan().SequenceEqual(b);

    public bool TryGetByteCount(int capacity, out int bytes)
    {
        bytes = 0;
        var length = (long)Stride * Height;
        if (Width <= 0 || Height <= 0 || Stride < (long)Width * 4 || length > capacity ||
            AnchorOffsetX < 0 || AnchorOffsetX >= Width || AnchorOffsetY < 0 || AnchorOffsetY >= Height)
            return false;
        if (Regions is { } regions)
        {
            if (regions.Length > MaxRegionRects) return false;
            foreach (var rect in regions)
                if (!rect.Fits(Width, Height)) return false;
        }
        bytes = (int)length;
        return true;
    }
}

public interface IFrameTransport : IDisposable
{
    bool TryWriteFrame(FrameInfo info, ReadOnlySpan<byte> pixels);

    FrameWriteResult TryWriteChangedFrame(FrameInfo info, ReadOnlySpan<byte> pixels) =>
        TryWriteFrame(info, pixels) ? FrameWriteResult.Published : FrameWriteResult.Failed;

    // A failed read may overwrite scratch. Only consume it when a read succeeds.
    bool TryReadFrame(ref byte[] scratch, out FrameInfo info, ref uint? lastSequence);
}

public readonly record struct SurfaceInfo(
    long Hwnd, int OffsetX, int OffsetY, int Width, int Height, int Stride, int PixelOffset, ulong ContentVersion)
{
    public long ByteCount => (long)Stride * Height;
}

// Signed physical pixel coordinates relative to the projected root window.
public readonly record struct CursorOverlay(int X, int Y, bool Visible);

public readonly record struct ProjectionFrameInfo(
    long TimestampTicks, CaptionDragRect Caption, SurfaceInfo[] Surfaces, int PayloadBytes, CursorOverlay Cursor = default)
{
    public const int MaxSurfaces = 16;
    public SurfaceInfo Root => Surfaces[0];
}

public interface IProjectionFrameTransport : IFrameTransport
{
    FrameWriteResult TryWriteProjectionFrame(long timestampTicks, CaptionDragRect caption,
        ReadOnlySpan<CapturedSurface> surfaces, CursorOverlay cursor = default);
    bool TryReadProjectionFrame(ref byte[] scratch, out ProjectionFrameInfo frame, ref uint? lastSequence,
        IReadOnlyDictionary<long, ulong>? appliedVersions = null);
}
