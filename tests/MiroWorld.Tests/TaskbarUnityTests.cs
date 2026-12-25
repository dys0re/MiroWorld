using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using MiroWorld.Core;
using MiroWorld.Host;
using MiroWorld.Windows;
using static MiroWorld.Windows.TaskbarUnityBridge;

namespace MiroWorld.Tests;

public sealed class TaskbarUnityTests
{
    [Fact]
    public void ThumbButtonUsesNativeX64Layout()
    {
        Assert.Equal(8, IntPtr.Size);
        Assert.Equal(552, Marshal.SizeOf<ThumbButton>());
        Assert.Equal(0, Marshal.OffsetOf<ThumbButton>(nameof(ThumbButton.Mask)));
        Assert.Equal(4, Marshal.OffsetOf<ThumbButton>(nameof(ThumbButton.Id)));
        Assert.Equal(8, Marshal.OffsetOf<ThumbButton>(nameof(ThumbButton.Bitmap)));
        Assert.Equal(16, Marshal.OffsetOf<ThumbButton>(nameof(ThumbButton.Icon)));
        Assert.Equal(24, Marshal.OffsetOf<ThumbButton>(nameof(ThumbButton.Tooltip)));
        Assert.Equal(544, Marshal.OffsetOf<ThumbButton>(nameof(ThumbButton.Flags)));
    }

    [Fact]
    public void TaskbarList3HasCompleteNativeVtableOrder()
    {
        string[] expected = ["HrInit", "AddTab", "DeleteTab", "ActivateTab", "SetActiveAlt", "MarkFullscreenWindow",
            "SetProgressValue", "SetProgressState", "RegisterTab", "UnregisterTab", "SetTabOrder", "SetTabActive",
            "ThumbBarAddButtons", "ThumbBarUpdateButtons", "ThumbBarSetImageList", "SetOverlayIcon",
            "SetThumbnailTooltip", "SetThumbnailClip"];
        Assert.Equal(expected, typeof(ITaskbarList3).GetMethods().OrderBy(m => m.MetadataToken).Select(m => m.Name));
    }

    [Fact]
    public void ExplorerFailureIsNonFatalAndOnlyThumbClicksRouteCommands()
    {
        const int created = 0xC000, command = 0x0111, click = 0x1800 << 16;
        var attempts = 0;
        using var bridge = new TaskbarUnityBridge(() =>
        {
            attempts++;
            throw new COMException("Explorer unavailable", unchecked((int)0x80040154));
        }, created);
        var events = new List<int>();
        bridge.ToggleOwner += () => events.Add(1001);
        bridge.OpenTaskView += () => events.Add(1002);
        bridge.CloseProjection += () => events.Add(1003);

        bridge.UpdateOwnerState(OwnerRole.Human);
        Assert.True(bridge.ProcessMessage(1, created, 0));
        bridge.UpdateOwnerState(OwnerRole.Agent);
        Assert.True(bridge.ProcessMessage(1, created, 0));
        Assert.False(bridge.ProcessMessage(1, command, 1001));
        Assert.False(bridge.ProcessMessage(1, command, click | 42));
        Assert.False(bridge.ProcessMessage(1, command + 1, click | 1002));
        foreach (var id in new[] { 1001, 1002, 1003 })
            Assert.True(bridge.ProcessMessage(1, command, click | id));
        Assert.Equal(new[] { 1001, 1002, 1003 }, events);

        bridge.Dispose();
        bridge.Dispose();
        bridge.UpdateOwnerState(OwnerRole.Human);
        Assert.False(bridge.ProcessMessage(1, created, 0));
        Assert.False(bridge.ProcessMessage(1, command, click | 1001));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public Task GlobalHotkeyRoutesMultipleIdsAndReleasesBothRegistrations() => OnSta(() =>
    {
        using var manager = new GlobalHotkeyManager(message => throw new InvalidOperationException(message));
        var events = new List<int>();
        const int wmHotkey = 0x0312;
        Assert.True(manager.Register(11, Keys.F23, () => events.Add(11)));
        Assert.True(manager.Register(22, Keys.F24, () => events.Add(22)));
        Assert.False(manager.Register(11, Keys.F24, () => events.Add(-1)));
        SendMessage(manager.Handle, wmHotkey, 22, 0);
        SendMessage(manager.Handle, wmHotkey, 99, 0);
        SendMessage(manager.Handle, wmHotkey, 11, 0);
        Assert.Equal(new[] { 22, 11 }, events);
        manager.Dispose();
        using var next = new GlobalHotkeyManager(message => throw new InvalidOperationException(message));
        Assert.True(next.Register(12, Keys.F23, () => { }));
        Assert.True(next.Register(23, Keys.F24, () => { }));
    });

    [Fact]
    public Task ForegroundProjectionRequiresAnExactLiveHandle() => OnSta(() =>
    {
        using var unrelated = new Form();
        using var first = new ProjectedWindowForm(new WindowInfo(1, "First", "test", 1, 360, 240, OwnerRole.Agent), new FrameReader());
        using var second = new ProjectedWindowForm(new WindowInfo(2, "Second", "test", 1, 360, 240, OwnerRole.Agent), new FrameReader());
        using var uncreated = new ProjectedWindowForm(new WindowInfo(3, "Uncreated", "test", 1, 360, 240, OwnerRole.Agent), new FrameReader());
        var projections = new Dictionary<long, ProjectedWindowForm> { [1] = first, [2] = second, [3] = uncreated };
        _ = first.Handle;
        var secondHwnd = second.Handle;

        Assert.Null(MainForm.FindForegroundProjection(unrelated.Handle, projections));
        Assert.Null(MainForm.FindForegroundProjection(nint.Zero, projections));
        Assert.Equal(new KeyValuePair<long, ProjectedWindowForm>(2, second),
            MainForm.FindForegroundProjection(secondHwnd, projections));
        Assert.False(uncreated.IsHandleCreated);

        second.Dispose();
        Assert.Null(MainForm.FindForegroundProjection(secondHwnd, projections));
    });

    [Fact]
    public Task ProjectionUsesFullClientAndResyncsToTheCapturedPixelSize() => OnSta(() =>
    {
        var reader = new FrameReader();
        using var form = new ProjectedWindowForm(new WindowInfo(1, "Child title", "test", 1, 360, 240, OwnerRole.Agent), reader);
        _ = form.Handle;
        Assert.Equal(new Size(360, 240), form.ClientSize);
        Assert.Equal(FormBorderStyle.None, form.FormBorderStyle);
        Assert.Empty(form.Controls);
        Assert.Null(form.Owner);
        form.ReadFrame();
        Assert.Equal(new Size(313, 197), form.ClientSize);
        Assert.Equal(form.Size, form.ClientSize);
        Assert.Equal((0.0, 0.0), ProjectedWindowForm.NormalizePoint(Point.Empty, form.ClientSize));
        Assert.Equal((312.0 / 313, 196.0 / 197), ProjectedWindowForm.NormalizePoint(new Point(312, 196), form.ClientSize));
        Assert.Equal((0.5, 0.5), ProjectedWindowForm.NormalizePoint(new Point(35, 20), new Size(70, 40)));
        Assert.Equal(13, ProjectedWindowForm.HitTest(new Point(5, 5), form.ClientSize));
        Assert.Equal(1, ProjectedWindowForm.HitTest(new Point(6, 6), form.ClientSize));
        Assert.Equal(17, ProjectedWindowForm.HitTest(new Point(312, 196), form.ClientSize));
        var icon = (Icon)SystemIcons.Information.Clone();
        form.UpdateWindowMetadata("New title", icon);
        form.UpdateWindowMetadata("Latest title", null);
        Assert.Equal("Latest title", form.Text);
        Assert.Equal(icon.Handle, SendMessage(form.Handle, 0x007F, 1, 0));
        form.Dispose();
        Assert.Equal(1, reader.Disposals);
    });

    private static async Task OnSta(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); completion.SetResult(); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private sealed class FrameReader : IFrameTransport
    {
        public int Disposals { get; private set; }
        public bool TryWriteFrame(FrameInfo info, ReadOnlySpan<byte> pixels) => throw new NotSupportedException();
        public bool TryReadFrame(ref byte[] scratch, out FrameInfo info, ref uint? lastSequence)
        {
            info = new FrameInfo(313, 197, 313 * 4, 1);
            if (lastSequence.HasValue)
                return false;
            scratch = new byte[info.Stride * info.Height];
            lastSequence = 1;
            return true;
        }
        public void Dispose() => Disposals++;
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);
}
