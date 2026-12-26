using System.Drawing;
using System.IO;
using MiroWorld.Host;
using MiroWorld.Windows;
using Rect = MiroWorld.Windows.WindowEnumerator.Rect;

namespace MiroWorld.Tests;

public sealed class M42CaptionAndFocusTests
{
    [Fact]
    public void CaptionRoundTripsAcrossSlots()
    {
        using var writer = SharedMemoryFrameChannel.CreateWriter(4096);
        using var reader = SharedMemoryFrameChannel.OpenReader(writer.ChannelPath, 4096);
        byte[] scratch = [];
        uint? sequence = null;
        foreach (var caption in new CaptionDragRect[] { new(8, 6, 16, 8), default, new(-1, 4, -5, 7), new(1, 2, 3, 0) })
        {
            var frame = new FrameInfo(32, 32, 128, 1, Caption: caption);
            Assert.True(writer.TryWriteFrame(frame, new byte[4096]));
            Assert.True(reader.TryReadFrame(ref scratch, out var actual, ref sequence));
            Assert.Equal(frame, actual);
        }
    }

    [Fact]
    public void WrongVersionRejectedEvenWithCorrectLength()
    {
        using var writer = SharedMemoryFrameChannel.CreateWriter(8);
        var path = Path.Combine(Path.GetDirectoryName(writer.ChannelPath)!, $"{Guid.NewGuid():N}.shm");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.DeleteOnClose);
        file.SetLength(8 + 2 * (304 + 8));
        file.Position = 4;
        file.Write(BitConverter.GetBytes(1));
        file.Flush();
        Assert.Throws<InvalidDataException>(() => SharedMemoryFrameChannel.OpenReader(path, 8));
    }

    private static readonly CaptionDragRect Caption = new(24, 6, 150, 24);
    private static readonly Size Size = new(300, 200);

    [Fact]
    public void LayoutUsesScreenBoundsButReturnsMainRelativeCaption()
    {
        var main = new Rect { Left = -300, Top = 100, Right = 0, Bottom = 300 };
        var title = main;
        title.Bottom = 130;
        var buttons = title;
        buttons.Left = -118;
        CaptionDragRect Layout(bool rtl, params Rect[] overlays) =>
            WindowCaptionResolver.ComputeSafeRect(main, title, buttons, 3, 16, 8, rtl, overlays);
        Assert.Equal(Caption, Layout(false));
        Assert.False(Layout(true).IsValid);
        Assert.False(Layout(false, new Rect { Left = -210, Top = 110, Right = -180, Bottom = 160 }).IsValid);
        Assert.Equal(Caption, Layout(false, new Rect { Left = -210, Top = 130, Right = -180, Bottom = 160 }));
    }

    [Theory]
    [InlineData(24, 6, 2)] [InlineData(173, 29, 2)] [InlineData(100, 15, 2)]
    [InlineData(12, 15, 1)] [InlineData(174, 15, 1)] [InlineData(200, 15, 1)]
    [InlineData(240, 15, 1)] [InlineData(280, 15, 1)] [InlineData(100, 30, 1)]
    [InlineData(100, 80, 1)] [InlineData(-1, 0, 1)] [InlineData(300, 15, 1)]
    [InlineData(0, 0, 13)] [InlineData(100, 5, 12)] [InlineData(299, 0, 14)]
    [InlineData(5, 80, 10)] [InlineData(294, 80, 11)]
    [InlineData(0, 199, 16)] [InlineData(100, 194, 15)] [InlineData(299, 199, 17)]
    public void LocalHitTest(int x, int y, int expected) => Assert.Equal(expected,
        ProjectedWindowForm.ResolveHitTest(new(x, y), Size, Size, Point.Empty, Caption, false, false));

    [Fact]
    public void ScaledCaptionRespectsAnchorAndInputOverrides()
    {
        int Hit(CaptionDragRect caption, bool alt = false, bool held = false) =>
            ProjectedWindowForm.ResolveHitTest(new(22, 13), Size, new(600, 400), new(20, 20), caption, alt, held);
        Assert.Equal(2, Hit(Caption));
        Assert.Equal(1, Hit(Caption, alt: true));
        Assert.Equal(1, Hit(Caption, held: true));
        Assert.Equal(1, Hit(default));
        Assert.Equal(1, Hit(Caption with { Width = -1 }));
        Assert.Equal(1, Hit(new(int.MaxValue, 0, int.MaxValue, 20)));
        Assert.Equal(1, ProjectedWindowForm.ResolveHitTest(Point.Empty, Size, Size, Point.Empty, Caption, true, false));
    }
}
