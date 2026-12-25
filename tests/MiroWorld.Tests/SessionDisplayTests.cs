using System.Drawing;
using System.Runtime.InteropServices;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed class SessionDisplayTests
{
    [Theory]
    [InlineData(1920, 1080, 1920, 1080)]
    [InlineData(2560, 1440, 2560, 1440)]
    [InlineData(3840, 2160, 3840, 2160)]
    [InlineData(7680, 4320, 3840, 2160)]
    [InlineData(5120, 1440, 3840, 1080)]
    [InlineData(2160, 3840, 1215, 2160)]
    [InlineData(400, 300, 640, 480)]
    public void FitsPhysicalPixelsWithinSessionLimits(int screenWidth, int screenHeight, int width, int height)
    {
        Assert.Equal((width, height, 150), RdpChildSessionHost.CalculateSessionDisplay(new Size(screenWidth, screenHeight), 144));
    }

    [Theory]
    [InlineData(48, 100)]
    [InlineData(96, 100)]
    [InlineData(120, 125)]
    [InlineData(144, 150)]
    [InlineData(160, 175)]
    [InlineData(192, 200)]
    [InlineData(600, 500)]
    public void DpiChangesOnlyTheScaleFactor(int dpi, int scaleFactor)
    {
        Assert.Equal((1920, 1080, scaleFactor), RdpChildSessionHost.CalculateSessionDisplay(new Size(1920, 1080), dpi));
    }

    [Fact]
    public void NativeInputMatchesX64Win32Layout() => Assert.Equal(40, Marshal.SizeOf<ChildWindowInputInjector.NativeInput>());
}
