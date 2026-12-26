using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed class M53AtomicReanchorTests
{
    [Theory]
    [InlineData(-1L, 1080L, 0, 0, 0, 1079)]
    [InlineData(long.MinValue, long.MaxValue, -1920, -540, -1920, 539)]
    [InlineData(long.MaxValue, long.MinValue, -1920, -540, -1, -540)]
    public void OutsideDesktopRequiresClamping(long x, long y, int left, int top, int expectedX, int expectedY)
    {
        Assert.False(ChildWindowInputInjector.TryResolveDesktopPoint(x, y, left, top, 1920, 1080, false, out _, out _));
        Assert.True(ChildWindowInputInjector.TryResolveDesktopPoint(x, y, left, top, 1920, 1080, true, out var rx, out var ry));
        Assert.Equal((expectedX, expectedY), (rx, ry));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(-1, 1)]
    [InlineData(1, -1)]
    public void InvalidDesktopDimensionsAreRejected(int width, int height)
    {
        Assert.False(ChildWindowInputInjector.TryResolveDesktopPoint(0, 0, 0, 0, width, height, true, out _, out _));
        Assert.False(ChildWindowInputInjector.TryResolveDesktopPoint(0, 0, 0, 0, width, height, false, out _, out _));
    }

    [Fact]
    public void UnrepresentableDesktopPointIsRejectedEvenAfterClamping()
    {
        Assert.False(ChildWindowInputInjector.TryResolveDesktopPoint(long.MaxValue, 0, int.MaxValue, 0, 2, 1, true, out _, out _));
    }
}
