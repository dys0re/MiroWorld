using System.Drawing;
using System.IO;
using MiroWorld.Host;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed class M5RegionAndPerfTests
{
    private static readonly RegionRect[] Cutout = [new(0, 0, 2, 4), new(2, 0, 2, 2)];
    private static readonly FrameInfo Frame = new(4, 4, 16, 1, Regions: Cutout);

    [Fact]
    public void V3RoundTripsRegionsAndRejectsInvalidGeometry()
    {
        using var writer = SharedMemoryFrameChannel.CreateWriter(64);
        using var reader = SharedMemoryFrameChannel.OpenReader(writer.ChannelPath, 64);
        byte[] pixels = new byte[64], scratch = [];
        uint? sequence = null;
        foreach (var frame in new[] { Frame, Frame with { Regions = [] } })
        {
            Assert.True(writer.TryWriteFrame(frame, pixels));
            Assert.True(reader.TryReadFrame(ref scratch, out var received, ref sequence));
            Assert.Equal(frame.Regions!, received.Regions ?? []);
        }
        Assert.False(writer.TryWriteFrame(Frame with { Regions = [new(3, 0, 2, 1)] }, pixels));
        Assert.False(writer.TryWriteFrame(Frame with { Regions = [new(0, 0, 0, 1)] }, pixels));
        Assert.False(writer.TryWriteFrame(Frame with { Regions = Enumerable.Repeat(Cutout[0], 17).ToArray() }, pixels));
    }

    [Fact]
    public void V3RejectsPreviousVersionAtCorrectLength()
    {
        using var writer = SharedMemoryFrameChannel.CreateWriter(64);
        var path = Path.Combine(Path.GetDirectoryName(writer.ChannelPath)!, $"{Guid.NewGuid():N}.shm");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.DeleteOnClose);
        file.SetLength(8 + 2 * (304 + 64));
        file.Position = 4;
        file.Write(BitConverter.GetBytes(2));
        file.Flush();
        Assert.Throws<InvalidDataException>(() => SharedMemoryFrameChannel.OpenReader(path, 64));
    }

    [Fact]
    public void ChangedFramesIgnoreTimestampButPublishPixelAndMetadataChanges()
    {
        using var writer = SharedMemoryFrameChannel.CreateWriter(64);
        using var reader = SharedMemoryFrameChannel.OpenReader(writer.ChannelPath, 64);
        byte[] pixels = new byte[64], scratch = [];
        uint? sequence = null;
        void Publish(FrameInfo frame)
        {
            Assert.Equal(FrameWriteResult.Published, writer.TryWriteChangedFrame(frame, pixels));
            Assert.True(reader.TryReadFrame(ref scratch, out _, ref sequence));
        }
        Publish(Frame);
        var first = sequence;
        Assert.Equal(FrameWriteResult.Unchanged, writer.TryWriteChangedFrame(Frame with { TimestampTicks = 2, Regions = [.. Cutout] }, pixels));
        Assert.False(reader.TryReadFrame(ref scratch, out _, ref sequence));
        Assert.Equal(first, sequence);
        pixels[0] = 1;
        Publish(Frame);
        var moved = Frame with { AnchorOffsetX = 1 };
        Publish(moved);
        var captioned = moved with { Caption = new(0, 0, 2, 1) };
        Publish(captioned);
        Publish(captioned with { Regions = [Cutout[0], new(2, 0, 2, 3)] });
    }

    [Fact]
    public void NormalizationPreservesMainEvenWhenContained()
    {
        RegionRect main = new(1, 1, 2, 2), outer = new(0, 0, 20, 20);
        var members = Enumerable.Range(0, 17).Select(x => new RegionRect(x, 0, 1, 1)).ToArray();
        Assert.Equal(new[] { main, outer }, PrintWindowFrameCapture.NormalizeRegions([main, .. members, outer, main]));
        Assert.Null(PrintWindowFrameCapture.NormalizeRegions(members));
    }

    [Fact]
    public void DisplayRegionsScaleSharedEdgesAndSkipFullClientCutouts()
    {
        Size client = new(7, 9), frame = new(4, 4);
        var regions = ProjectedWindowForm.ResolveDisplayRegions(client, frame, Cutout);
        Assert.Equal(new Rectangle(0, 0, 4, 9), regions[0]);
        Assert.Equal(new Rectangle(4, 0, 3, 5), regions[1]);
        Assert.False(ProjectedWindowForm.IsFullRectangular(client, regions));
        Assert.True(ProjectedWindowForm.IsFullRectangular(client, ProjectedWindowForm.ResolveDisplayRegions(client, frame, null)));
        Assert.True(ProjectedWindowForm.IsFullRectangular(client, ProjectedWindowForm.ResolveDisplayRegions(client, frame, [new(0, 0, 4, 4)])));
    }

    [Fact]
    public void PngIgnoresUnusedBgrxByte()
    {
        var png = WindowFramePng.Encode(new FrameInfo(1, 1, 4, 1), [1, 2, 3, 0]);
        using var stream = new MemoryStream(Convert.FromBase64String(png));
        using var bitmap = new Bitmap(stream);
        Assert.Equal(Color.FromArgb(255, 3, 2, 1), bitmap.GetPixel(0, 0));
    }
}
