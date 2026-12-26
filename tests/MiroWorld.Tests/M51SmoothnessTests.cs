using MiroWorld.Core;
using MiroWorld.SessionAgent;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed class M51SmoothnessTests
{
    [Theory]
    [InlineData(40, 30, true)]
    [InlineData(41, 30, false)]
    [InlineData(40, 29, false)]
    [InlineData(0, 30, false)]
    [InlineData(40, -1, false)]
    public void CaptureCompatibilityIgnoresTranslation(int width, int height, bool expected)
    {
        var snapshot = new WindowEnumerator.Rect { Right = 40, Bottom = 30 };
        var current = new WindowEnumerator.Rect { Left = -10, Top = 20, Right = width - 10, Bottom = height + 20 };
        Assert.Equal(expected, PrintWindowFrameCapture.IsCaptureSizeCompatible(snapshot, current));
        Assert.Equal(width > 0 && height > 0, PrintWindowFrameCapture.IsCaptureSizeCompatible(current, current));
    }

    [Fact]
    public void NativeValidationRejectsInvalidWindowAndWrongSession()
    {
        var pid = Environment.ProcessId;
        var session = WtsChildSessionService.CurrentSessionId;
        Assert.False(WindowEnumerator.IsWindowVisibleWithBounds(0, pid));
        Assert.True(ChildWindowInputInjector.IsProcessInSession(pid, session));
        Assert.False(ChildWindowInputInjector.IsProcessInSession(pid, session + 1));
        Assert.False(ChildWindowInputInjector.IsProcessInSession(0, session));
    }

    [Fact]
    public void CadenceBacksOffOnTenthUnchangedFrameAndRecoversImmediately()
    {
        var unchanged = 0;
        for (var i = 0; i < 9; i++)
            Assert.Equal(16, ProjectionSession.CaptureInterval(FrameWriteResult.Unchanged, ref unchanged));
        Assert.Equal(67, ProjectionSession.CaptureInterval(FrameWriteResult.Unchanged, ref unchanged));
        Assert.Equal(67, ProjectionSession.CaptureInterval(FrameWriteResult.Unchanged, ref unchanged));
        Assert.Equal(16, ProjectionSession.CaptureInterval(FrameWriteResult.Published, ref unchanged));
        Assert.Equal(0, unchanged);
    }
}

public sealed partial class SessionAgentPipeTests
{
    [Fact]
    public async Task ProjectedInputWithWrongPidFailsBeforeEnumeration()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var calls = 0;
        var server = new SessionAgentServer(name, session, new NamedPipeSessionValidator(), () =>
        {
            Interlocked.Increment(ref calls);
            return [TestWindow];
        }, new TestCapture()).RunAsync(budget.Token);
        try
        {
            using var rpc = await new NamedPipeRpcClient(name, session).ConnectAsync(CallTimeout, budget.Token);
            var start = RpcRequest.Create(RpcAction.StartProjection, hwnd: TestWindow.Hwnd);
            var projection = await rpc.SendAsync(start, CallTimeout, budget.Token);
            Assert.Equal(TestWindow.Hwnd, projection.ReadResult<StartProjectionResult>().Hwnd);
            var before = Volatile.Read(ref calls);
            var input = RpcRequest.Create(RpcAction.SendWindowInput, hwnd: TestWindow.Hwnd, targetPid: TestWindow.Pid + 1,
                input: new(InputEventKind.Click, OwnerRole.Agent, NormX: 0.25, NormY: 0.75));
            var response = await rpc.SendAsync(input, CallTimeout, budget.Token);
            Assert.StartsWith("WINDOW_GONE:", response.Error);
            Assert.Equal(before, Volatile.Read(ref calls));
        }
        finally { await StopAsync(server, budget); }
    }
}
