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
