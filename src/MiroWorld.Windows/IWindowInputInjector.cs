using MiroWorld.Core;

namespace MiroWorld.Windows;

public interface IWindowInputInjector
{
    bool TrySendInput(WindowInfo window, WindowInputEvent input, out string error);
    bool TryResizeWindow(WindowInfo window, int width, int height, out string error);
}
