using MiroWorld.Core;

namespace MiroWorld.Windows;

public interface IWindowIconProvider
{
    byte[]? GetIconPng(WindowInfo window);
}
