using System.Security.AccessControl;
using System.Security.Principal;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed class SharedMemoryFrameChannelTests
{
    [Fact]
    public async Task ConcurrentReaderNeverAcceptsTornHeaderOrPixels()
    {
        const int capacity = 1024 * 1024;
        using var writer = SharedMemoryFrameChannel.CreateWriter(capacity);
        using var reader = SharedMemoryFrameChannel.OpenReader(writer.ChannelPath, capacity);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var scratch = Array.Empty<byte>();
        uint? sequence = null;
        Assert.False(reader.TryReadFrame(ref scratch, out _, ref sequence));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = Task.Run(async () =>
        {
            var pixels = new byte[capacity];
            await start.Task.WaitAsync(budget.Token);
            for (var stamp = 1; stamp <= 1500; stamp++)
            {
                budget.Token.ThrowIfCancellationRequested();
                var height = 511 + (stamp & 1);
                var bytes = pixels.AsSpan(0, 2048 * height);
                bytes.Fill((byte)stamp);
                Assert.True(writer.TryWriteFrame(new FrameInfo(512, height, 2048, stamp), bytes));
                if (stamp % 20 == 0)
                    await Task.Delay(1, budget.Token);
            }
        });
        var accepted = 0;
        start.SetResult();
        long lastStamp = 0;
        try
        {
            while (lastStamp != 1500)
            {
                budget.Token.ThrowIfCancellationRequested();
                if (write.IsFaulted)
                    await write;
                if (!reader.TryReadFrame(ref scratch, out var frame, ref sequence))
                {
                    await Task.Yield();
                    continue;
                }
                Assert.True(frame.TimestampTicks > lastStamp);
                lastStamp = frame.TimestampTicks;
                Assert.Equal(511 + (int)(lastStamp & 1), frame.Height);
                Assert.Equal(512, frame.Width);
                Assert.Equal(2048, frame.Stride);
                Assert.Equal(-1, scratch.AsSpan(0, frame.Stride * frame.Height).IndexOfAnyExcept((byte)lastStamp));
                accepted++;
            }
            Assert.True(accepted > 1);
        }
        finally
        {
            await budget.CancelAsync();
            // Wait for the writer before disposing its view even if an assertion failed.
            try { await write; }
            catch (OperationCanceledException) when (budget.IsCancellationRequested) { }
        }
    }

    [Fact]
    public void InvalidOrOversizeFrameCannotReplaceLastPublishedFrame()
    {
        using var writer = SharedMemoryFrameChannel.CreateWriter(64);
        using var reader = SharedMemoryFrameChannel.OpenReader(writer.ChannelPath, 64);
        var info = new FrameInfo(4, 4, 16, 40);
        var payload = Enumerable.Repeat((byte)7, 64).ToArray();
        Assert.True(writer.TryWriteFrame(info, payload));
        Assert.False(writer.TryWriteFrame(info with { Height = 5 }, new byte[80]));
        Assert.False(writer.TryWriteFrame(info with { Width = int.MaxValue }, payload));
        Assert.False(writer.TryWriteFrame(info with { Stride = -16 }, payload));
        Assert.False(writer.TryWriteFrame(info, new byte[63]));
        Assert.False(reader.TryWriteFrame(info, payload));
        var scratch = Array.Empty<byte>();
        uint? sequence = null;
        Assert.True(reader.TryReadFrame(ref scratch, out var actual, ref sequence));
        Assert.Equal(info, actual);
        Assert.Equal(payload, scratch);
        Assert.False(reader.TryReadFrame(ref scratch, out _, ref sequence));
    }

    [Fact]
    public void ChannelUsesProtectedCurrentUserAclAndIsRemovedAfterHandlesClose()
    {
        using var writer = SharedMemoryFrameChannel.CreateWriter(64);
        var path = writer.ChannelPath;
        Assert.EndsWith(".shm", path);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiroWorld.Data", "Frames"),
            Path.GetDirectoryName(path));
        var acl = new FileInfo(path).GetAccessControl();
        Assert.True(acl.AreAccessRulesProtected);
        var rule = Assert.Single(acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>());
        Assert.Equal(WtsChildSessionService.CurrentUser, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.False(rule.IsInherited);
        Assert.True(rule.FileSystemRights.HasFlag(FileSystemRights.Read | FileSystemRights.Write));
        using (SharedMemoryFrameChannel.OpenReader(path, 64))
        {
            Assert.True(File.Exists(path));
            writer.Dispose();
        }
        Assert.False(File.Exists(path));
    }
}
