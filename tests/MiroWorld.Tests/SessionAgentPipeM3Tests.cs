using System.Collections.Concurrent;
using MiroWorld.Core;
using MiroWorld.SessionAgent;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed partial class SessionAgentPipeTests
{
    [Fact]
    public async Task InputAndResizeArbitrateEveryRequestAndPropagateNativeRejection()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var injector = new TestInputInjector();
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var pid = TestWindow.Pid;
        var server = new SessionAgentServer(name, session, new NamedPipeSessionValidator(),
            () => [TestWindow with { Pid = Volatile.Read(ref pid) }], new TestCapture(), injector).RunAsync(budget.Token);
        try
        {
            using var rpc = await new NamedPipeRpcClient(name, session).ConnectAsync(CallTimeout, budget.Token);
            Task<RpcResponse> Send(RpcRequest request) => rpc.SendAsync(request, CallTimeout, budget.Token);
            Task<RpcResponse> Assign(OwnerRole role) => Send(RpcRequest.Create(RpcAction.SetWindowOwner, hwnd: TestWindow.Hwnd, owner: role));
            Task<RpcResponse> Global(OwnerRole role) => Send(RpcRequest.Create(RpcAction.SetInputOwner, owner: role));
            Task<RpcResponse> Input(OwnerRole role, long? hwnd = null) => Send(RpcRequest.Create(RpcAction.SendWindowInput,
                hwnd: hwnd ?? TestWindow.Hwnd, input: new(InputEventKind.Click, role, NormX: 0.25, NormY: 0.75)));
            Task<RpcResponse> Resize(int width, int height) => Send(RpcRequest.Create(RpcAction.ResizeWindow,
                hwnd: TestWindow.Hwnd, width: width, height: height));

            Assert.StartsWith("NOT_FOUND:", (await Input(OwnerRole.Agent, long.MaxValue)).Error);
            Assert.StartsWith("CONFLICT:", (await Input(OwnerRole.Agent)).Error);
            Assert.StartsWith("CONFLICT:", (await Input(OwnerRole.Human)).Error);
            Assert.StartsWith("CONFLICT:", (await Resize(640, 480)).Error);
            Assert.Empty(injector.Inputs);
            Assert.Equal(TestWindow, Assert.Single((await Send(RpcRequest.Create(RpcAction.ListWindows)))
                .ReadResult<ListWindowsResult>().Windows));
            Assert.True((await Input(OwnerRole.Agent)).ReadResult<SendWindowInputResult>().Executed);
            Volatile.Write(ref pid, TestWindow.Pid + 1);
            Assert.StartsWith("CONFLICT:", (await Input(OwnerRole.Agent)).Error);
            Assert.Single(injector.Inputs);
            Assert.Equal(OwnerRole.Human, (await Assign(OwnerRole.Human)).ReadResult<SetWindowOwnerResult>().Owner);
            Assert.StartsWith("CONFLICT:", (await Input(OwnerRole.Agent)).Error);
            Assert.True((await Input(OwnerRole.Human)).ReadResult<SendWindowInputResult>().Executed);
            Assert.StartsWith("INVALID:", (await Resize(159, 480)).Error);
            Assert.StartsWith("INVALID:", (await Resize(640, 2161)).Error);
            Assert.Equal(new ResizeWindowResult(TestWindow.Hwnd, 640, 480), (await Resize(640, 480)).ReadResult<ResizeWindowResult>());
            Assert.Equal((TestWindow.Hwnd, 640, 480), Assert.Single(injector.Sizes));
            Assert.True((await Global(OwnerRole.Human)).Success);
            Assert.True((await Assign(OwnerRole.Agent)).Success);
            Assert.StartsWith("CONFLICT:", (await Input(OwnerRole.Agent)).Error);
            Assert.StartsWith("CONFLICT:", (await Input(OwnerRole.Human)).Error);
            Assert.True((await Global(OwnerRole.Agent)).Success);
            injector.Reject = true;
            Assert.StartsWith("REJECTED:", (await Input(OwnerRole.Agent)).Error);
            Assert.Equal(new[] { OwnerRole.Agent, OwnerRole.Human, OwnerRole.Agent }, injector.Inputs.Select(i => i.Input.Actor));
        }
        finally { await StopAsync(server, budget); }
    }

    [Fact]
    public async Task ScreenshotRpcEncodesTheCapturedBgraFrame()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var server = new SessionAgentServer(name, session, new NamedPipeSessionValidator(), () => [TestWindow],
            new TestCapture(), new TestInputInjector()).RunAsync(budget.Token);
        try
        {
            using var rpc = await new NamedPipeRpcClient(name, session).ConnectAsync(CallTimeout, budget.Token);
            var absent = await rpc.SendAsync(RpcRequest.Create(RpcAction.CaptureWindowPng, hwnd: long.MaxValue), CallTimeout, budget.Token);
            Assert.StartsWith("NOT_FOUND:", absent.Error);
            var response = await rpc.SendAsync(RpcRequest.Create(RpcAction.CaptureWindowPng, hwnd: TestWindow.Hwnd), CallTimeout, budget.Token);
            var result = response.ReadResult<CaptureWindowPngResult>();
            Assert.Equal((TestWindow.Hwnd, 4, 4), (result.Hwnd, result.Width, result.Height));
            Assert.Equal(PngSignature, Convert.FromBase64String(result.PngBase64)[..8]);
        }
        finally { await StopAsync(server, budget); }
    }

    [Fact]
    public void NativeInjectorRejectsParentSessionBeforeAttemptingInputOrResize()
    {
        var injector = new ChildWindowInputInjector(WtsChildSessionService.CurrentSessionId);
        Assert.False(injector.TrySendInput(TestWindow, new(InputEventKind.Click, OwnerRole.Agent), out var inputError));
        Assert.False(injector.TryResizeWindow(TestWindow, 640, 480, out var resizeError));
        Assert.Contains("child session", inputError);
        Assert.Contains("child session", resizeError);
    }

    internal static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    internal sealed class TestInputInjector : IWindowInputInjector
    {
        public ConcurrentQueue<(long Hwnd, WindowInputEvent Input)> Inputs { get; } = new();
        public ConcurrentQueue<(long Hwnd, int Width, int Height)> Sizes { get; } = new();
        public volatile bool Reject;
        public bool TrySendInput(WindowInfo window, WindowInputEvent input, out string error)
        {
            Inputs.Enqueue((window.Hwnd, input));
            error = Reject ? "Could not activate target." : string.Empty;
            return !Reject;
        }
        public bool TryResizeWindow(WindowInfo window, int width, int height, out string error)
        {
            Sizes.Enqueue((window.Hwnd, width, height));
            error = string.Empty;
            return true;
        }
    }
}
