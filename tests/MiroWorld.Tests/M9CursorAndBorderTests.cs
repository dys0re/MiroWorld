using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using MiroWorld.Core;
using MiroWorld.Host;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed class M9CursorAndBorderTests
{
    [Fact]
    public void V5CursorUpdatesPreservePixelVersionsAndReuseBothSlots()
    {
        using var writer = SharedMemoryFrameChannel.CreateWriter(8);
        using var reader = SharedMemoryFrameChannel.OpenReader(writer.ChannelPath, 8);
        var pixels = Marshal.AllocHGlobal(8);
        try
        {
            byte[] expected = [1, 2, 3, 4, 5, 6, 7, 8];
            Marshal.Copy(expected, 0, pixels, expected.Length);
            CapturedSurface[] surfaces = [new(1, 0, 0, 1, 1, 4, pixels, 5), new(2, -2, 3, 1, 1, 4, pixels + 4, 6)];
            byte[] scratch = [];
            uint? sequence = null;

            ProjectionFrameInfo Publish(CursorOverlay cursor, IReadOnlyDictionary<long, ulong>? applied = null)
            {
                Assert.Equal(FrameWriteResult.Published, writer.TryWriteProjectionFrame(10, default, surfaces, cursor));
                Assert.True(reader.TryReadProjectionFrame(ref scratch, out var frame, ref sequence, applied));
                Assert.Equal(cursor, frame.Cursor);
                Assert.Equal(5UL, frame.Root.ContentVersion);
                Assert.Equal(6UL, frame.Surfaces[1].ContentVersion);
                return frame;
            }

            Publish(new(0, 0, true));
            var warm = Publish(new(-2, 3, true));
            Assert.Equal(expected, scratch);
            var applied = warm.Surfaces.ToDictionary(s => s.Hwnd, s => s.ContentVersion);

            // With both slots warm, cursor-only updates must neither read nor write pixel bytes.
            Marshal.WriteInt64(pixels, 0);
            Array.Clear(scratch);
            foreach (var cursor in new CursorOverlay[] { new(2, -3, true), new(2, -3, false) })
            {
                var prior = sequence;
                Publish(cursor, applied);
                Assert.Equal(prior + 2, sequence);
                Assert.All(scratch, value => Assert.Equal(0, value));

                uint? fresh = null;
                byte[] full = [];
                Assert.True(reader.TryReadProjectionFrame(ref full, out _, ref fresh));
                Assert.Equal(expected, full);
            }

            Assert.Equal(FrameWriteResult.Unchanged, writer.TryWriteProjectionFrame(11, default, surfaces, new(2, -3, false)));
            Assert.False(reader.TryReadProjectionFrame(ref scratch, out _, ref sequence));
        }
        finally { Marshal.FreeHGlobal(pixels); }
    }

    [Fact]
    public void V5RejectsV4AtCorrectLength()
    {
        using var writer = SharedMemoryFrameChannel.CreateWriter(8);
        var path = Path.Combine(Path.GetDirectoryName(writer.ChannelPath)!, $"{Guid.NewGuid():N}.shm");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.DeleteOnClose);
        file.SetLength(8 + 2 * (688 + 8));
        file.Position = 4;
        file.Write(BitConverter.GetBytes(4));
        file.Flush();
        var error = Assert.Throws<InvalidDataException>(() => SharedMemoryFrameChannel.OpenReader(path, 8));
        Assert.Equal("Unsupported frame channel version.", error.Message);
    }

    [Theory]
    [InlineData(4, 5, true, true, 4, 5, null, null)]
    [InlineData(-18, 32, true, true, null, null, 2, 2)]
    [InlineData(-10, 32, true, true, null, null, null, null)]
    [InlineData(50, 50, true, true, null, null, null, null)]
    [InlineData(-18, 32, true, false, null, null, null, null)]
    [InlineData(4, 5, false, true, null, null, null, null)]
    public void CursorMapsOnlyInsideAgentOwnedSurfaces(int x, int y, bool visible, bool agentOwned,
        int? rootX, int? rootY, int? satelliteX, int? satelliteY)
    {
        var cursor = new CursorOverlay(x, y, visible);
        static Point? Expected(int? x, int? y) => x is int px && y is int py ? new Point(px, py) : null;
        Assert.Equal(Expected(rootX, rootY), ProjectedWindowForm.MapAgentCursor(cursor, agentOwned, Point.Empty, new(50, 50)));
        Assert.Equal(Expected(satelliteX, satelliteY), ProjectedWindowForm.MapAgentCursor(cursor, agentOwned, new(-20, 30), new(10, 10)));
    }

    [Theory]
    [InlineData(OwnerRole.Agent)]
    [InlineData(OwnerRole.Human)]
    public void RenderersDrawOnAnOffscreenBitmap(OwnerRole role)
    {
        using var bitmap = new Bitmap(64, 64);
        using var graphics = Graphics.FromImage(bitmap);
        ProjectedWindowForm.DrawOwnershipBorder(graphics, new(4, 4, 52, 52), role);
        Assert.NotEqual(0, bitmap.GetPixel(20, 4).A);
        Assert.Equal(0, bitmap.GetPixel(20, 1).A);
        Assert.Equal(0, bitmap.GetPixel(32, 32).A);
        ProjectedWindowForm.DrawOwnershipBorder(graphics, new(0, 0, 1, 1), role);
        ProjectedWindowForm.DrawOwnershipBorder(graphics, new(0, 0, 0, 1), role);
        ProjectedWindowForm.DrawOwnershipBorder(graphics, Rectangle.Empty, role);
        ProjectedWindowForm.DrawAgentCursor(graphics, 32, 32);
        Assert.NotEqual(0, bitmap.GetPixel(32, 32).A);
        ProjectedWindowForm.DrawAgentCursor(graphics, 63, 63);
    }
}
