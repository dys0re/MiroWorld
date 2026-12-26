using System.Drawing;
using MiroWorld.Core;
using MiroWorld.Host;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed class M52DragFluidityTests
{
    [Theory]
    [InlineData(false, -50, -30, -62, -38, -12, -8)]
    [InlineData(false, 400, 300, 388, 292, 307, 231)]
    [InlineData(true, -50, -30, -79, -48, -12, -8)]
    [InlineData(true, 400, 300, 521, 392, 307, 231)]
    public void MainWindowPointClampsOnlyWhenRequested(bool scaled, int x, int y,
        int unclampedX, int unclampedY, int clampedX, int clampedY)
    {
        var frame = new Size(320, 240);
        var client = scaled ? new Size(240, 180) : frame;
        var anchor = new Point(12, 8);
        var point = new Point(x, y);

        Assert.Equal(new Point(unclampedX, unclampedY),
            ProjectedWindowForm.ToMainWindowPoint(point, client, frame, anchor, clamp: false));
        var clamped = new Point(clampedX, clampedY);
        Assert.Equal(clamped, ProjectedWindowForm.ToMainWindowPoint(point, client, frame, anchor, clamp: true));
        Assert.Equal(clamped, ProjectedWindowForm.ToMainWindowPoint(point, client, frame, anchor));
    }

    [Theory]
    [InlineData(InputEventKind.MouseMove, true, true)]
    [InlineData(InputEventKind.MouseUp, true, true)]
    [InlineData(InputEventKind.MouseMove, false, false)]
    [InlineData(InputEventKind.MouseUp, false, false)]
    [InlineData(InputEventKind.MouseDown, true, false)]
    [InlineData(InputEventKind.Click, true, false)]
    [InlineData(InputEventKind.DoubleClick, true, false)]
    [InlineData(InputEventKind.MouseWheel, true, false)]
    [InlineData(InputEventKind.KeyDown, true, false)]
    [InlineData(InputEventKind.KeyUp, true, false)]
    [InlineData(InputEventKind.TextInput, true, false)]
    public void OffWindowPointerRequiresDragEventAndLiveFamilyState(InputEventKind kind, bool hasLiveState, bool expected)
    {
        Assert.Equal(expected, ChildWindowInputInjector.AllowsOffWindowPointer(kind, hasLiveState));
    }
}
