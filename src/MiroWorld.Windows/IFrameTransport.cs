namespace MiroWorld.Windows;

public readonly record struct FrameInfo(int Width, int Height, int Stride, long TimestampTicks,
    int AnchorOffsetX = 0, int AnchorOffsetY = 0)
{
    public bool TryGetByteCount(int capacity, out int bytes)
    {
        bytes = 0;
        var length = (long)Stride * Height;
        if (Width <= 0 || Height <= 0 || Stride < (long)Width * 4 || length > capacity ||
            AnchorOffsetX < 0 || AnchorOffsetX >= Width || AnchorOffsetY < 0 || AnchorOffsetY >= Height)
            return false;
        bytes = (int)length;
        return true;
    }
}

public interface IFrameTransport : IDisposable
{
    bool TryWriteFrame(FrameInfo info, ReadOnlySpan<byte> pixels);

    // A failed read may overwrite scratch. Only consume it when a read succeeds.
    bool TryReadFrame(ref byte[] scratch, out FrameInfo info, ref uint? lastSequence);
}
