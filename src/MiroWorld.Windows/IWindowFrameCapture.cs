using MiroWorld.Core;

namespace MiroWorld.Windows;

public interface IWindowFrameCapture
{
    bool TryCapture(WindowInfo window, int capacityBytes, ref byte[] scratch, out FrameInfo info);
}
