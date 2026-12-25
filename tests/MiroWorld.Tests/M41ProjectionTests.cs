using System.Drawing;
using System.IO.Pipes;
using MiroWorld.Core;
using MiroWorld.Host;
using MiroWorld.SessionAgent;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed partial class SessionAgentPipeTests
{
    [Fact]
    public async Task HiddenAndMinimizedWindowKeepsProjectionUntilDestroyed()
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var form = new System.Windows.Forms.Form { Text = "M4.1 liveness test" };
            using var context = new System.Windows.Forms.ApplicationContext();
            form.Shown += async (_, _) =>
            {
                try { await CheckWindowLivenessAsync(form); result.TrySetResult(); }
                catch (Exception ex) { result.TrySetException(ex); }
                finally { context.ExitThread(); }
            };
            form.Show();
            System.Windows.Forms.Application.Run(context);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static async Task CheckWindowLivenessAsync(System.Windows.Forms.Form form)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var hwnd = form.Handle;
        var pid = Environment.ProcessId;
        var enumerator = new WindowEnumerator();
        var server = new SessionAgentServer(name, session, new NamedPipeSessionValidator(),
            () => enumerator.ListWindows().Where(w => w.Hwnd == hwnd).ToArray()).RunAsync(budget.Token);
        try
        {
            using var rpc = await new NamedPipeRpcClient(name, session).ConnectAsync(CallTimeout, budget.Token);
            Task<RpcResponse> Send(RpcAction action) => rpc.SendAsync(action == RpcAction.ListWindows
                ? RpcRequest.Create(action) : RpcRequest.Create(action, hwnd: hwnd, targetPid: pid), CallTimeout, budget.Token);
            async Task<ListWindowsResult> List() => (await Send(RpcAction.ListWindows)).ReadResult<ListWindowsResult>();

            Assert.True(WindowEnumerator.IsWindowAlive(hwnd, pid));
            Assert.False(WindowEnumerator.IsWindowAlive(hwnd, pid + 1));
            var initial = (await Send(RpcAction.StartProjection)).ReadResult<StartProjectionResult>();
            foreach (var minimize in new[] { true, false })
            {
                if (minimize) form.WindowState = System.Windows.Forms.FormWindowState.Minimized;
                else { form.WindowState = System.Windows.Forms.FormWindowState.Normal; form.Hide(); }
                Assert.True(WindowEnumerator.IsWindowAlive(hwnd, pid));
                Assert.StartsWith("WINDOW_HIDDEN:", (await Send(RpcAction.CaptureWindowPng)).Error);
                var listed = await List();
                Assert.Empty(listed.Windows);
                Assert.Equal((long)hwnd, Assert.Single(listed.ProjectedHwnds!));
            }
            form.Show();
            Assert.Equal(initial, (await Send(RpcAction.StartProjection)).ReadResult<StartProjectionResult>());
            form.Dispose();
            Assert.False(WindowEnumerator.IsWindowAlive(hwnd, pid));
            Assert.StartsWith("WINDOW_GONE:", (await Send(RpcAction.CaptureWindowPng)).Error);
            Assert.Empty((await List()).ProjectedHwnds!);
        }
        finally { await StopAsync(server, budget); }
    }
}

public sealed class M41ProjectionTests
{
    [Theory]
    [InlineData(InputEventKind.KeyDown)]
    [InlineData(InputEventKind.KeyUp)]
    [InlineData(InputEventKind.TextInput)]
    public void KeyboardInputRequiresFamilyForeground(InputEventKind kind)
    {
        Assert.False(WindowFamilyResolver.IsInputTargetEligible(kind, false, true));
        Assert.True(WindowFamilyResolver.IsInputTargetEligible(kind, true, false));
    }

    [Theory]
    [InlineData(InputEventKind.MouseDown)]
    [InlineData(InputEventKind.MouseUp)]
    [InlineData(InputEventKind.MouseMove)]
    [InlineData(InputEventKind.Click)]
    [InlineData(InputEventKind.DoubleClick)]
    [InlineData(InputEventKind.MouseWheel)]
    public void PointerInputCanUseFamilyMenuOrCapture(InputEventKind kind)
    {
        Assert.True(WindowFamilyResolver.IsInputTargetEligible(kind, false, true));
        Assert.False(WindowFamilyResolver.IsInputTargetEligible(kind, false, false));
    }

    [Theory]
    [InlineData(20, 10, -80, -30)]
    [InlineData(100, 40, 0, 0)]
    public void CuaScreenshotPixelsAreRelativeToMainWindowAnchor(int x, int y, int expectedX, int expectedY)
    {
        var input = new WindowInputEvent(InputEventKind.Click, OwnerRole.Agent, 0.5, 0.5, X: x, Y: y);
        var translated = CuaHttpServer.TranslateActionRequest(input, new(501, 201, 100, 40));
        Assert.Equal(input with { X = expectedX, Y = expectedY, NormX = null, NormY = null }, translated);
    }

    [Theory]
    [InlineData(0.04, 0.05, 100, 40, false, -80, -30)]
    [InlineData(0.2, 0.2, 100, 40, false, 0, 0)]
    [InlineData(0.5, 0.75, 100, 40, false, 150, 110)]
    [InlineData(1.0, 1.0, 0, 0, true, 500, 200)]
    public void CuaNormalizedCoordinatesUseUnionDimensions(double nx, double ny, int offsetX, int offsetY,
        bool hasExpandedBounds, int expectedX, int expectedY)
    {
        var input = new WindowInputEvent(InputEventKind.MouseWheel, OwnerRole.Agent, nx, ny, WheelDelta: 120);
        var translated = CuaHttpServer.TranslateActionRequest(input, new(501, 201, offsetX, offsetY, hasExpandedBounds));
        Assert.Equal(input with { X = expectedX, Y = expectedY, NormX = null, NormY = null }, translated);
    }

    [Fact]
    public void CuaUnexpandedScreenshotPreservesNormalizedInput()
    {
        var input = new WindowInputEvent(InputEventKind.Click, OwnerRole.Agent, 0.5, 0.75);
        Assert.Same(input, CuaHttpServer.TranslateActionRequest(input, new(501, 201, 0, 0)));
    }

    [Fact]
    public void UnionLayoutAndFrameTransportPreserveMainAnchorAndPopupCoordinates()
    {
        var main = new WindowEnumerator.Rect { Left = 100, Top = 200, Right = 140, Bottom = 250 };
        WindowEnumerator.Rect[] popups =
        [
            new() { Left = 88, Top = 181, Right = 110, Bottom = 216 },
            new() { Left = 130, Top = 240, Right = 164, Bottom = 265 }
        ];
        const int capacity = 76 * 84 * 4;
        Assert.True(PrintWindowFrameCapture.TryGetFrameLayout(main, popups, capacity, out var union, out var frame));
        Assert.Equal((88, 181, 164, 265), (union.Left, union.Top, union.Right, union.Bottom));
        Assert.Equal((76, 84, 76 * 4, 12, 19), (frame.Width, frame.Height, frame.Stride, frame.AnchorOffsetX, frame.AnchorOffsetY));
        Assert.False(PrintWindowFrameCapture.TryGetFrameLayout(main, popups, capacity - 1, out _, out _));
        Assert.True(PrintWindowFrameCapture.TryGetFrameLayout(main, [], capacity, out _, out var closed));
        Assert.Equal((40, 50, 0, 0), (closed.Width, closed.Height, closed.AnchorOffsetX, closed.AnchorOffsetY));

        using var writer = SharedMemoryFrameChannel.CreateWriter(capacity);
        using var reader = SharedMemoryFrameChannel.OpenReader(writer.ChannelPath, capacity);
        Assert.True(writer.TryWriteFrame(frame, new byte[capacity]));
        uint? sequence = null;
        byte[] scratch = [];
        Assert.True(reader.TryReadFrame(ref scratch, out var decoded, ref sequence));
        Assert.Equal(frame, decoded);

        var size = new Size(decoded.Width, decoded.Height);
        var anchor = new Point(decoded.AnchorOffsetX, decoded.AnchorOffsetY);
        var origin = new Point(600, 400);
        var expanded = ProjectedWindowForm.Reanchor(origin, Point.Empty, anchor);
        Assert.Equal(new Point(588, 381), expanded);
        Assert.Equal(origin, ProjectedWindowForm.Reanchor(expanded, anchor, Point.Empty));
        foreach (var (point, expected) in new[] { (new Point(1, 2), new Point(-11, -17)),
                     (anchor, Point.Empty), (new Point(75, 83), new Point(63, 64)) })
        {
            var relative = ProjectedWindowForm.ToMainWindowPoint(point, size, size, anchor);
            Assert.Equal(expected, relative);
            Assert.Equal(expected.X, ChildWindowInputInjector.ResolveCoordinate(relative.X, null, main.Width));
            Assert.Equal(expected.Y, ChildWindowInputInjector.ResolveCoordinate(relative.Y, null, main.Height));
        }
    }

    [Theory]
    [InlineData(InputEventKind.MouseDown, true)]
    [InlineData(InputEventKind.Click, true)]
    [InlineData(InputEventKind.DoubleClick, true)]
    [InlineData(InputEventKind.MouseMove, false)]
    [InlineData(InputEventKind.MouseUp, false)]
    [InlineData(InputEventKind.MouseWheel, false)]
    [InlineData(InputEventKind.KeyDown, false)]
    [InlineData(InputEventKind.KeyUp, false)]
    [InlineData(InputEventKind.TextInput, false)]
    public void OnlyInitialPointerActionsMayActivate(InputEventKind kind, bool expected) =>
        Assert.Equal(expected, ChildWindowInputInjector.CanInitiateActivation(kind));

    [Fact]
    public async Task CancelledQueuedRequestDoesNotWriteAndStartedRequestDrainsResponse()
    {
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(budget.Token), pipe.ConnectAsync(budget.Token));
        using var connection = new NamedPipeRpcConnection(pipe, 0);
        using var firstCancellation = new CancellationTokenSource();
        using var queuedCancellation = new CancellationTokenSource();
        var first = RpcRequest.Create(RpcAction.Heartbeat);
        var inflight = connection.SendAsync(first, TimeSpan.FromSeconds(5), firstCancellation.Token);
        Assert.Equal(first.Id, (await RpcMessages.ReadAsync<RpcRequest>(server, budget.Token))!.Id);
        var queued = connection.SendAsync(RpcRequest.Create(RpcAction.Heartbeat), TimeSpan.FromSeconds(5), queuedCancellation.Token);
        await queuedCancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        await firstCancellation.CancelAsync();
        await RpcMessages.WriteAsync(server, RpcResponse.Ok(first.Id, true), budget.Token);
        Assert.Equal(first.Id, (await inflight).Id);

        var next = RpcRequest.Create(RpcAction.Heartbeat);
        var sendNext = connection.SendAsync(next, TimeSpan.FromSeconds(5));
        Assert.Equal(next.Id, (await RpcMessages.ReadAsync<RpcRequest>(server, budget.Token))!.Id);
        await RpcMessages.WriteAsync(server, RpcResponse.Ok(next.Id, true), budget.Token);
        Assert.Equal(next.Id, (await sendNext).Id);
    }
}
