using System.Drawing;
using System.Runtime.InteropServices;
using MiroWorld.Core;
using MiroWorld.Host;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed class M6SatelliteProjectionTests
{
    [Fact]
    public void RoundTripAndGeometryOnlyUpdatesReuseBothSlots()
    {
        using var writer = SharedMemoryFrameChannel.CreateWriter(16);
        using var reader = SharedMemoryFrameChannel.OpenReader(writer.ChannelPath, 16);
        var pixels = Marshal.AllocHGlobal(16);
        try
        {
            var expected = Enumerable.Range(1, 16).Select(n => (byte)n).ToArray();
            Marshal.Copy(expected, 0, pixels, 16);
            CapturedSurface[] surfaces = [new(1, 0, 0, 2, 1, 8, pixels, 5),
                new(2, -30, 40, 1, 1, 4, pixels + 8, 6), new(3, 50, -60, 1, 1, 4, pixels + 12, 7)];
            var caption = new CaptionDragRect(0, 0, 1, 1);
            byte[] scratch = [];
            uint? sequence = null;
            Assert.Equal(FrameWriteResult.Published, writer.TryWriteProjectionFrame(10, caption, surfaces));
            Assert.True(reader.TryReadProjectionFrame(ref scratch, out var frame, ref sequence));
            Assert.Equal(10, frame.TimestampTicks);
            Assert.Equal(caption, frame.Caption);
            Assert.Equal(16, frame.PayloadBytes);
            Assert.Equal(new SurfaceInfo[] { new(1, 0, 0, 2, 1, 8, 0, 5),
                new(2, -30, 40, 1, 1, 4, 8, 6), new(3, 50, -60, 1, 1, 4, 12, 7) }, frame.Surfaces);
            Assert.Equal(expected, scratch);
            var applied = frame.Surfaces.ToDictionary(s => s.Hwnd, s => s.ContentVersion);
            for (var x = 1; x <= 2; x++)
            {
                // Poison the source after both slots are warm: a redundant copy would corrupt the final read.
                if (x == 2) Marshal.WriteByte(pixels, 8, 0);
                surfaces[1] = surfaces[1] with { OffsetX = x };
                var prior = sequence;
                Assert.Equal(FrameWriteResult.Published, writer.TryWriteProjectionFrame(11, caption, surfaces));
                Array.Clear(scratch);
                Assert.True(reader.TryReadProjectionFrame(ref scratch, out frame, ref sequence, applied));
                Assert.Equal(prior + 2, sequence);
                Assert.Equal(x, frame.Surfaces[1].OffsetX);
                Assert.Equal(6UL, frame.Surfaces[1].ContentVersion);
                Assert.All(scratch, b => Assert.Equal(0, b));
            }
            Assert.Equal(FrameWriteResult.Unchanged, writer.TryWriteProjectionFrame(12, caption, surfaces));
            Assert.False(reader.TryReadProjectionFrame(ref scratch, out _, ref sequence));
            uint? fresh = null;
            Assert.True(reader.TryReadProjectionFrame(ref scratch, out _, ref fresh));
            Assert.Equal(sequence, fresh);
            Assert.Equal(expected, scratch);
        }
        finally { Marshal.FreeHGlobal(pixels); }
    }

    [Fact]
    public void InvalidDescriptorsNeverPublish()
    {
        using var writer = SharedMemoryFrameChannel.CreateWriter(4);
        var root = new CapturedSurface(1, 0, 0, 1, 1, 4, 1, 1);
        void Reject(CapturedSurface[] values) => Assert.Equal(FrameWriteResult.Failed,
            writer.TryWriteProjectionFrame(0, default, values));
        Reject([]);
        Reject(new CapturedSurface[17]);
        Reject([root, root]);
        Reject([root with { Hwnd = 0 }]);
        Reject([root with { OffsetX = -1 }]);
        Reject([root with { OffsetY = 1 }]);
        Reject([root with { Stride = 8 }]);
        Reject([root with { Height = 2 }]);
        Reject([root with { Width = int.MaxValue }]);
        Reject([root with { ContentVersion = 0 }]);
    }

    [Theory]
    [InlineData(-20, 30, 1)]
    [InlineData(20, -30, 2)]
    public void MapsSatelliteCoordinates(int x, int y, int scale)
    {
        var offset = new Size(x, y);
        var bounds = SatelliteWindowForm.ScreenBounds(new(100, 200), offset, new(10, 10),
            new(100 * scale, 100 * scale), new(100, 100));
        Assert.Equal(new Point(100 + scale * x, 200 + scale * y), bounds.Location);
        Assert.Equal(new Point(x + 3, y + 4), SatelliteWindowForm.RootPoint(new(3 * scale, 4 * scale),
            offset, bounds.Size, new(10, 10)));
    }

    [Fact]
    public void OnlyPassiveHoverRequiresFocus()
    {
        Assert.False(ProjectedWindowForm.AllowMouse(InputEventKind.MouseMove, false, false));
        Assert.True(ProjectedWindowForm.AllowMouse(InputEventKind.MouseMove, false, true));
        Assert.True(ProjectedWindowForm.AllowMouse(InputEventKind.MouseMove, true, false));
        Assert.True(ProjectedWindowForm.AllowMouse(InputEventKind.MouseDown, false, false));
    }
}
