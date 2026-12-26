using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text.Json;
using MiroWorld.Core;
using MiroWorld.Host;
using MiroWorld.Mcp;
using MiroWorld.SessionAgent;
using MiroWorld.Windows;
using static MiroWorld.Tests.SessionAgentPipeTests;

namespace MiroWorld.Tests;

public sealed class M82DragHWheelJpegTests
{
    private static readonly WindowInfo Agent = new(42, "Agent window", "agent", 7, 64, 48, OwnerRole.Agent);

    [Theory]
    [InlineData(-360)]
    [InlineData(360)]
    public void HorizontalWheelEmitsAbsoluteMoveAndSignedDelta(int delta)
    {
        var input = new WindowInputEvent(InputEventKind.MouseHWheel, OwnerRole.Agent, X: 2, Y: 3, WheelDelta: delta);
        Assert.True(input.IsValid());
        Assert.False((input with { WheelDelta = 0 }).IsValid());
        Assert.False((input with { X = null }).IsValid());
        Assert.True(WindowFamilyResolver.AllowsMenuOrCapture(input.Kind));
        var events = new List<ChildWindowInputInjector.NativeInput>();
        ChildWindowInputInjector.AddMouseInputs(events, input, 100, 200);

        var packet = Assert.Single(events).Data.Mouse;
        Assert.Equal(0x1000u | 0xC001u, packet.Flags);
        Assert.Equal(delta, unchecked((int)packet.Data));
        Assert.Equal((100, 200), (packet.X, packet.Y));
    }

    [Theory]
    [InlineData("left", -480)]
    [InlineData("right", 480)]
    public async Task ScrollSendsHorizontalWheel(string direction, int delta)
    {
        var harness = new Harness();
        var screenshotId = await harness.CaptureAsync();
        var response = await Call(harness.Service, "scroll", new { screenshot_id = screenshotId, x = 12, y = 15, direction, amount = 4 });

        Assert.True(response.Ok, response.ErrorMessage);
        Assert.Equal(new WindowInputEvent(InputEventKind.MouseHWheel, OwnerRole.Agent, X: 8, Y: 9, WheelDelta: delta),
            Assert.Single(harness.Inputs));
    }

    [Theory]
    [InlineData(50, 2)]
    [InlineData(350, 14)]
    [InlineData(1500, 30)]
    public void DragPointsInterpolateAndEndExactly(int duration, int expectedSteps)
    {
        var points = CuaCommandService.BuildDragPoints(-13, 34, 18, -47, duration);
        Assert.Equal(expectedSteps, points.Length);
        for (var i = 0; i < points.Length; i++)
        {
            var fraction = (i + 1d) / expectedSteps;
            Assert.Equal(((int)Math.Round(-13 + 31 * fraction), (int)Math.Round(34 - 81 * fraction)), points[i]);
        }
        Assert.Equal((18, -47), points[^1]);
    }

    [Fact]
    public async Task DragPressesMovesAndReleasesAtMappedPoints()
    {
        var delays = new List<int>();
        var harness = new Harness(delay: (ms, _) => { delays.Add(ms); return Task.CompletedTask; });
        var response = await Call(harness.Service, "drag", DragArgs(await harness.CaptureAsync()));

        Assert.True(response.Ok, response.ErrorMessage);
        Assert.Equal(new[] { 25, 25, 25, 25 }, delays);
        Assert.Equal(new[]
        {
            Mouse(InputEventKind.MouseDown, 0, 0, MouseButtonKind.Right),
            Mouse(InputEventKind.MouseMove, 10, 5),
            Mouse(InputEventKind.MouseMove, 20, 10),
            Mouse(InputEventKind.MouseMove, 30, 15),
            Mouse(InputEventKind.MouseMove, 40, 20),
            Mouse(InputEventKind.MouseUp, 40, 20, MouseButtonKind.Right)
        }, harness.Inputs);
    }

    [Fact]
    public async Task HumanTakeoverAbortsDragAndPreservesOriginalErrorAfterCleanup()
    {
        var harness = new Harness(onInput: (request, input) =>
            input.Kind == InputEventKind.MouseMove && input.X == 20
                ? RpcResponse.Reject(request.Id, "CONFLICT: Human took over.")
                : input.Kind == InputEventKind.MouseUp
                    ? RpcResponse.Reject(request.Id, "REJECTED: Cleanup failed.")
                    : RpcResponse.Ok(request.Id, new SendWindowInputResult(Agent.Hwnd, true)));
        var response = await Call(harness.Service, "drag", DragArgs(await harness.CaptureAsync()));

        Assert.False(response.Ok);
        Assert.Equal("HUMAN_CONTROL", response.ErrorCode);
        Assert.Equal("CONFLICT: Human took over.", response.ErrorMessage);
        Assert.Equal(new[]
        {
            Mouse(InputEventKind.MouseDown, 0, 0, MouseButtonKind.Right),
            Mouse(InputEventKind.MouseMove, 10, 5),
            Mouse(InputEventKind.MouseMove, 20, 10),
            Mouse(InputEventKind.MouseUp, 10, 5, MouseButtonKind.Right)
        }, harness.Inputs);
    }

    [Theory]
    [InlineData(RpcAction.SetWindowOwner, false)]
    [InlineData(RpcAction.SetWindowOwner, true)] // Taking over a different window still preempts session-wide input.
    [InlineData(RpcAction.SetInputOwner, false)]
    public async Task SessionAgentReleasesHeldButtonOnHumanTakeoverAndStillRejectsAgentInput(RpcAction takeover, bool otherWindow)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var injector = new TestInputInjector();
        var target = otherWindow ? Agent with { Hwnd = 43, Pid = 8 } : Agent;
        var server = new SessionAgentServer(name, session, new NamedPipeSessionValidator(),
            () => otherWindow ? [Agent, target] : [Agent], inputInjector: injector).RunAsync(budget.Token);
        try
        {
            var timeout = TimeSpan.FromSeconds(5);
            using var rpc = await new NamedPipeRpcClient(name, session).ConnectAsync(timeout, budget.Token);
            Task<RpcResponse> Send(RpcRequest request) => rpc.SendAsync(request, timeout, budget.Token);
            Task<RpcResponse> SendInput(WindowInputEvent input) => Send(RpcRequest.Create(RpcAction.SendWindowInput,
                hwnd: Agent.Hwnd, targetPid: Agent.Pid, input: input));

            Assert.True((await Send(RpcRequest.Create(RpcAction.ListWindows))).Success);
            var down = Mouse(InputEventKind.MouseDown, 8, 9, MouseButtonKind.Right);
            var secondDown = down with { Button = MouseButtonKind.Middle };
            var secondUp = secondDown with { Kind = InputEventKind.MouseUp };
            var move = Mouse(InputEventKind.MouseMove, 18, 19) with { NormX = 0.25, NormY = 0.5 };
            foreach (var input in new[] { down, secondDown, secondUp, move })
                Assert.True((await SendInput(input)).Success);

            var request = takeover == RpcAction.SetWindowOwner
                ? RpcRequest.Create(takeover, hwnd: target.Hwnd, targetPid: target.Pid, owner: OwnerRole.Human)
                : RpcRequest.Create(takeover, owner: OwnerRole.Human);
            Assert.True((await Send(request)).Success);
            var cleanup = move with { Kind = InputEventKind.MouseUp, Actor = OwnerRole.Human, Button = down.Button };
            var expected = new[] { down, secondDown, secondUp, move, cleanup }.Select(input => (Agent.Hwnd, input));
            Assert.Equal(expected, injector.Inputs.ToArray());

            foreach (var input in new[] { cleanup with { Actor = OwnerRole.Agent }, move })
            {
                var denied = await SendInput(input);
                Assert.False(denied.Success);
                Assert.StartsWith("CONFLICT:", denied.Error);
            }
            Assert.Equal(expected, injector.Inputs.ToArray());
        }
        finally { await StopAsync(server, budget); }
    }

    [Fact]
    public async Task CancellationStillReleasesAndKeepsOtherPointerCallsOutOfDrag()
    {
        using var cancel = new CancellationTokenSource();
        var delaying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = new Harness(delay: (_, token) =>
        {
            delaying.SetResult();
            return Task.Delay(Timeout.Infinite, token);
        });
        var screenshotId = await harness.CaptureAsync();
        var drag = Call(harness.Service, "drag", DragArgs(screenshotId), cancel.Token);
        await delaying.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var click = Call(harness.Service, "click", new { screenshot_id = screenshotId, x = 12, y = 15 });
        var clickInterleaved = click.IsCompleted;
        cancel.Cancel();

        Assert.False(clickInterleaved);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drag);
        Assert.True((await click).Ok);
        Assert.Equal(new[]
        {
            Mouse(InputEventKind.MouseDown, 0, 0, MouseButtonKind.Right),
            Mouse(InputEventKind.MouseUp, 0, 0, MouseButtonKind.Right),
            Mouse(InputEventKind.Click, 8, 9, MouseButtonKind.Left)
        }, harness.Inputs);
    }

    [Theory]
    [InlineData(null, "image/jpeg", "FFD8")]
    [InlineData("png", "image/png", "89504E47")]
    public async Task ScreenshotReturnsRequestedEncoding(string? format, string mimeType, string signature)
    {
        var harness = new Harness();
        var response = await Call(harness.Service, "screenshot", format is null ? null : new { format });

        Assert.True(response.Ok, response.ErrorMessage);
        Assert.Equal(mimeType, response.ImageMimeType);
        Assert.Equal(mimeType, response.Data!.Value.GetProperty("mime_type").GetString());
        var bytes = Convert.FromBase64String(response.ImagePngBase64!);
        Assert.Equal(signature, Convert.ToHexString(bytes.AsSpan(0, signature.Length / 2)));
        using var stream = new MemoryStream(bytes);
        using var image = new Bitmap(stream);
        Assert.Equal(new Size(Agent.Width, Agent.Height), image.Size);
    }

    [Fact]
    public async Task ScreenshotRejectsUnsupportedFormat()
    {
        var harness = new Harness();
        var response = await Call(harness.Service, "screenshot", new { format = "gif" });
        Assert.Equal("INVALID_ARGUMENTS", response.ErrorCode);
    }

    [Fact]
    public async Task StdioListsTenToolsAndPropagatesJpegMimeType()
    {
        var harness = new Harness();
        using var input = new StringReader("""
            {"jsonrpc":"2.0","id":1,"method":"tools/list"}
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"miroworld_screenshot"}}
            """);
        using var output = new StringWriter();
        await new McpStdioServer(input, output, harness.Service.HandleAsync).RunAsync();

        using var replies = new StringReader(output.ToString());
        using var toolsReply = JsonDocument.Parse(replies.ReadLine()!);
        var tools = toolsReply.RootElement.GetProperty("result").GetProperty("tools");
        Assert.Equal(10, tools.GetArrayLength());
        Assert.Contains(tools.EnumerateArray(), tool => tool.GetProperty("name").GetString() == "miroworld_drag");
        using var screenshotReply = JsonDocument.Parse(replies.ReadLine()!);
        var result = screenshotReply.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        var image = result.GetProperty("content")[1];
        Assert.Equal("image", image.GetProperty("type").GetString());
        Assert.Equal("image/jpeg", image.GetProperty("mimeType").GetString());
    }

    private static object DragArgs(string screenshotId) => new
    {
        screenshot_id = screenshotId, start_x = 4, start_y = 6, end_x = 44, end_y = 26, duration_ms = 100, button = "right"
    };

    private static WindowInputEvent Mouse(InputEventKind kind, int x, int y, MouseButtonKind? button = null) =>
        new(kind, OwnerRole.Agent, X: x, Y: y, Button: button);

    private static Task<McpBridgeResponse> Call(CuaCommandService service, string operation, object? args,
        CancellationToken token = default) => service.HandleAsync(new(McpBridgeProtocol.Version, "test", operation,
            args is null ? null : JsonSerializer.SerializeToElement(args)), token);

    private sealed class Harness
    {
        public List<WindowInputEvent> Inputs { get; } = [];
        public CuaCommandService Service { get; }

        public Harness(Func<RpcRequest, WindowInputEvent, RpcResponse>? onInput = null,
            Func<int, CancellationToken, Task>? delay = null)
        {
            using var bitmap = new Bitmap(Agent.Width, Agent.Height);
            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            var capture = new CaptureWindowPngResult(Agent.Hwnd, bitmap.Width, bitmap.Height,
                Convert.ToBase64String(stream.ToArray()), 4, 6, true);
            Service = new CuaCommandService((_, request, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (request.Action == RpcAction.ListWindows)
                    return Task.FromResult(RpcResponse.Ok(request.Id, new ListWindowsResult([Agent])));
                if (request.Action == RpcAction.CaptureWindowPng)
                    return Task.FromResult(RpcResponse.Ok(request.Id, capture));
                Assert.Equal(RpcAction.SendWindowInput, request.Action);
                var input = request.Input!;
                Inputs.Add(input);
                return Task.FromResult(onInput?.Invoke(request, input) ??
                    RpcResponse.Ok(request.Id, new SendWindowInputResult(Agent.Hwnd, true)));
            }, delay: delay ?? ((_, _) => Task.CompletedTask));
        }

        public async Task<string> CaptureAsync()
        {
            var response = await Call(Service, "screenshot", new { format = "png" });
            Assert.True(response.Ok, response.ErrorMessage);
            return response.Data!.Value.GetProperty("screenshot_id").GetString()!;
        }
    }
}
