using MiroWorld.Core;

namespace MiroWorld.Windows;

public delegate bool FrameConsumer(FrameInfo info, ReadOnlySpan<byte> pixels);

public interface IWindowFrameCapture
{
    bool TryCapture(WindowInfo window, int capacityBytes, ref byte[] scratch, out FrameInfo info);

    bool TryCapture(WindowInfo window, int capacityBytes, FrameConsumer consume)
    {
        byte[] scratch = [];
        return TryCapture(window, capacityBytes, ref scratch, out var info) &&
            info.TryGetByteCount(Math.Min(capacityBytes, scratch.Length), out var length) &&
            consume(info, scratch.AsSpan(0, length));
    }
}

public readonly record struct CapturedSurface(
    long Hwnd, int OffsetX, int OffsetY, int Width, int Height, int Stride, nint Pixels, ulong ContentVersion);

public delegate FrameWriteResult ProjectionFrameConsumer(
    long timestampTicks, CaptionDragRect caption, ReadOnlySpan<CapturedSurface> surfaces, CursorOverlay cursor = default);

public interface IProjectionFrameCapture
{
    FrameWriteResult TryCaptureProjection(WindowInfo window, int capacityBytes, ProjectionFrameConsumer consume);
}
