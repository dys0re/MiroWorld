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

public sealed class M81McpAndCuaTests
{
    private static readonly WindowInfo Agent = new(42, "Agent window", "agent", 7, 1920, 1080, OwnerRole.Agent);
    private static readonly WindowInfo Human = new(43, "Human window", "human", 8, 640, 480, OwnerRole.Human);

    [Theory]
    [InlineData("Ctrl+A", 0x41, KeyModifiers.Ctrl)]
    [InlineData("Ctrl+Shift+S", 0x53, KeyModifiers.Ctrl | KeyModifiers.Shift)]
    [InlineData("Alt+F4", 0x73, KeyModifiers.Alt)]
    [InlineData("Enter", 0x0D, KeyModifiers.None)]
    [InlineData("Return", 0x0D, KeyModifiers.None)]
    [InlineData("Esc", 0x1B, KeyModifiers.None)]
    [InlineData("Del", 0x2E, KeyModifiers.None)]
    [InlineData("F12", 0x7B, KeyModifiers.None)]
    [InlineData("Left", 0x25, KeyModifiers.None)]
    [InlineData(" control + l ", 0x4C, KeyModifiers.Ctrl)]
    [InlineData("0", 0x30, KeyModifiers.None)]
    public void ParsesKeyChords(string spec, int expectedKey, KeyModifiers expectedModifiers)
    {
        Assert.True(KeyChordParser.TryParse(spec, out var key, out var modifiers, out var error), error);
        Assert.Equal(expectedKey, (int)key);
        Assert.Equal(expectedModifiers, modifiers);
        Assert.True(new WindowInputEvent(InputEventKind.KeyChord, OwnerRole.Agent, VirtualKey: key, Modifiers: modifiers).IsValid());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Ctrl+Ctrl+A")]
    [InlineData("Ctrl+Control+A")]
    [InlineData("Ctrl+Shift")]
    [InlineData("Win+R")]
    [InlineData("Meta+A")]
    [InlineData("Ctrl+Alt+Delete")]
    [InlineData("Alt+Shift+Ctrl+Del")]
    [InlineData("Ctrl+F13")]
    [InlineData("Ctrl+A+B")]
    [InlineData("Ctrl++A")]
    [InlineData("Ctrl+AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void RejectsUnsupportedKeyChords(string? spec)
    {
        Assert.False(KeyChordParser.TryParse(spec, out var key, out var modifiers, out var error));
        Assert.Equal(0, (int)key);
        Assert.Equal(KeyModifiers.None, modifiers);
        Assert.NotEmpty(error);
    }

    [Fact]
    public void KeyChordsRequireForegroundAndValidFlags()
    {
        Assert.False(ChildWindowInputInjector.CanInitiateActivation(InputEventKind.KeyChord));
        var input = new WindowInputEvent(InputEventKind.KeyChord, OwnerRole.Agent);
        Assert.False(input.IsValid());
        Assert.False((input with { VirtualKey = 0x41, Modifiers = (KeyModifiers)8 }).IsValid());
    }

    [Theory]
    [InlineData(1279, 719, 1280, 720, 1920, 1080, 12, 30, 1907, 1049)]
    [InlineData(640, 360, 1280, 720, 1920, 1080, 12, 30, 948, 510)]
    [InlineData(255, 127, 640, 480, 640, 480, 0, 0, 255, 127)]
    [InlineData(0, 0, 1280, 720, 1920, 1080, 12, 30, -12, -30)]
    [InlineData(0, 0, 1, 1, 20, 30, 2, 3, -2, -3)]
    public void MapsImageEdgesAndPopupPixels(int x, int y, int imageW, int imageH, int nativeW, int nativeH,
        int offsetX, int offsetY, int windowX, int windowY) =>
        Assert.Equal((windowX, windowY), CuaCommandService.MapImagePointToWindow(x, y, imageW, imageH, nativeW, nativeH, offsetX, offsetY));

    [Fact]
    public async Task McpPipeServerDeliversLargeResponseBeforeDisconnect()
    {
        var pipeName = $"MiroWorld-test-mcp-{Guid.NewGuid():N}";
        var png = Convert.ToBase64String(new byte[256 * 1024]);
        var service = FakeService([Agent], request => RpcResponse.Ok(request.Id,
            new CaptureWindowPngResult(Agent.Hwnd, 1920, 1080, png, 12, 30, true)));
        using var server = new McpPipeServer(WtsChildSessionService.CurrentSessionId, service, pipeName);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 3; i++)
        {
            using var pipe = ChildSessionPipeSecurity.CreateClient(pipeName);
            await pipe.ConnectAsync(budget.Token);
            var request = new McpBridgeRequest(McpBridgeProtocol.Version, $"capture-{i}", "screenshot",
                JsonSerializer.SerializeToElement(new { native = true, format = "png" }));
            await RpcMessages.WriteAsync(pipe, request, budget.Token);
            var response = await RpcMessages.ReadAsync<McpBridgeResponse>(pipe, budget.Token);
            Assert.NotNull(response);
            Assert.True(response.Ok, response.ErrorMessage);
            Assert.Equal(request.Id, response.Id);
            Assert.Equal(png, response.ImagePngBase64);
            Assert.Equal(1920, response.Data!.Value.GetProperty("image_width").GetInt32());
        }
    }

    [Fact]
    public async Task ListsOnlyAgentWindowsAndKeepsIdsStableUntilReset()
    {
        var service = FakeService([Human, Agent], _ => throw new InvalidOperationException());
        var first = await Call(service, "list_windows");
        var id = OnlyListedId(first);
        Assert.StartsWith("w_", id);
        Assert.Equal(id, OnlyListedId(await Call(service, "list_windows")));
        service.InvalidateAll();
        Assert.NotEqual(id, OnlyListedId(await Call(service, "list_windows")));
        Assert.Equal("WINDOW_GONE", (await Call(service, "type", new { text = "hello", window_id = id })).ErrorCode);
    }

    [Fact]
    public async Task AutoSelectsOnlyOneAgentWindowAndSendsAnAtomicKeyChord()
    {
        var service = FakeService([Human, Agent], request =>
        {
            Assert.Equal(RpcAction.SendWindowInput, request.Action);
            Assert.Equal(Agent.Hwnd, request.Hwnd);
            Assert.Equal(Agent.Pid, request.TargetPid);
            Assert.Equal(new WindowInputEvent(InputEventKind.KeyChord, OwnerRole.Agent, VirtualKey: 0x41,
                Modifiers: KeyModifiers.Ctrl), request.Input);
            return RpcResponse.Ok(request.Id, new SendWindowInputResult(Agent.Hwnd, true));
        });
        Assert.True((await Call(service, "key", new { key = "Ctrl+A" })).Ok);
        Assert.Equal("UNSUPPORTED_KEY", (await Call(service, "key", new { key = "Win+R" })).ErrorCode);
    }

    [Theory]
    [InlineData(false, "NO_AGENT_WINDOWS")]
    [InlineData(true, "AMBIGUOUS_WINDOW")]
    public async Task RequiresAUniqueAgentWindowForAutoSelection(bool multiple, string code)
    {
        var service = FakeService(multiple ? [Agent, Agent with { Hwnd = 44 }] : [Human], _ => throw new InvalidOperationException());
        Assert.Equal(code, (await Call(service, "type", new { text = "hello" })).ErrorCode);
    }

    [Fact]
    public async Task DownscalesPngAndUsesScreenshotBindingForPointerInput()
    {
        using var original = new Bitmap(1920, 1080);
        using var stream = new MemoryStream();
        original.Save(stream, ImageFormat.Png);
        var png = Convert.ToBase64String(stream.ToArray());
        var clock = new TestClock();
        var calls = new List<RpcRequest>();
        var service = FakeService([Agent], request =>
        {
            calls.Add(request);
            return request.Action == RpcAction.CaptureWindowPng
                ? RpcResponse.Ok(request.Id, new CaptureWindowPngResult(Agent.Hwnd, 1920, 1080, png, 12, 30, true))
                : RpcResponse.Ok(request.Id, new SendWindowInputResult(Agent.Hwnd, true));
        }, clock);

        Assert.Equal("INVALID_ARGUMENT", (await Call(service, "screenshot", new { native = true, max_width = 1280 })).ErrorCode);
        var screenshot = await Call(service, "screenshot", new { format = "png" });
        Assert.True(screenshot.Ok, screenshot.ErrorMessage);
        var capture = Assert.Single(calls);
        Assert.Equal(OwnerRole.Agent, capture.Actor);
        Assert.Equal(Agent.Pid, capture.TargetPid);
        var metadata = screenshot.Data!.Value;
        Assert.Equal(1280, metadata.GetProperty("image_width").GetInt32());
        Assert.Equal(720, metadata.GetProperty("image_height").GetInt32());
        using var decoded = new MemoryStream(Convert.FromBase64String(screenshot.ImagePngBase64!));
        using var scaled = new Bitmap(decoded);
        Assert.Equal(new Size(1280, 720), scaled.Size);
        Assert.Equal(png, (await Call(service, "screenshot", new { native = true, format = "png" })).ImagePngBase64);

        var id = ScreenshotId(screenshot);
        var point = new { screenshot_id = id, x = 1279, y = 719, direction = "down" };
        Assert.True((await Call(service, "scroll", point)).Ok);
        Assert.Equal(new WindowInputEvent(InputEventKind.MouseWheel, OwnerRole.Agent, X: 1907, Y: 1049, WheelDelta: -360), calls[^1].Input);
        Assert.Equal(Agent.Pid, calls[^1].TargetPid);
        Assert.Equal("INVALID_ARGUMENT", (await Call(service, "click", new { screenshot_id = id, x = 1280, y = 0 })).ErrorCode);
        Assert.Equal("STALE_SCREENSHOT", (await Call(service, "click", new { screenshot_id = id, window_id = "w_wrong", x = 0, y = 0 })).ErrorCode);
        Assert.Equal("STALE_SCREENSHOT", (await Call(service, "click", new { screenshot_id = "s_unknown", x = 0, y = 0 })).ErrorCode);
        clock.Timestamp += TimeSpan.FromSeconds(60).Ticks;
        Assert.Equal("STALE_SCREENSHOT", (await Call(service, "scroll", point)).ErrorCode);
        var fresh = ScreenshotId(await Call(service, "screenshot"));
        service.InvalidateAll();
        Assert.Equal("STALE_SCREENSHOT", (await Call(service, "click", new { screenshot_id = fresh, x = 0, y = 0 })).ErrorCode);
        Assert.Equal(4, calls.Count);
    }

    [Theory]
    [InlineData("CONFLICT: Human holds the input lease.", "HUMAN_CONTROL")]
    [InlineData("WINDOW_GONE: closed", "WINDOW_GONE")]
    [InlineData("NOT_FOUND: missing", "WINDOW_GONE")]
    [InlineData("REJECTED: Target window family is not foreground.", "NOT_FOREGROUND")]
    [InlineData("HOST_UPDATING: updating", "HOST_UPDATING")]
    [InlineData("SESSION_NOT_READY: disconnected", "SESSION_NOT_READY")]
    public async Task MapsChildRejections(string error, string code)
    {
        var service = FakeService([Agent], request => RpcResponse.Reject(request.Id, error));
        Assert.Equal(code, (await Call(service, "type", new { text = "hello" })).ErrorCode);
    }

    [Fact]
    public async Task SessionAgentRejectsAgentCaptureOfHumanOwnedWindowButAllowsLegacyCapture()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var server = new SessionAgentServer(name, session, new NamedPipeSessionValidator(), () => [Agent],
            new TestCapture(), new TestInputInjector()).RunAsync(budget.Token);
        try
        {
            var timeout = TimeSpan.FromSeconds(5);
            using var rpc = await new NamedPipeRpcClient(name, session).ConnectAsync(timeout, budget.Token);
            async Task<RpcResponse> Send(RpcAction action, OwnerRole? owner = null, OwnerRole? actor = null) =>
                await rpc.SendAsync(RpcRequest.Create(action, hwnd: Agent.Hwnd, targetPid: Agent.Pid, owner: owner, actor: actor), timeout, budget.Token);
            Assert.True((await Send(RpcAction.SetWindowOwner, owner: OwnerRole.Human)).Success);
            var denied = await Send(RpcAction.CaptureWindowPng, actor: OwnerRole.Agent);
            Assert.False(denied.Success);
            Assert.StartsWith("CONFLICT:", denied.Error);
            Assert.True((await Send(RpcAction.CaptureWindowPng)).Success);
        }
        finally { await StopAsync(server, budget); }
    }

    [Fact]
    public async Task StdioHandlesInitializationNotificationsPingToolListAndScreenshot()
    {
        using var reader = new StringReader("""
            {"jsonrpc":"2.0","id":"init","method":"initialize","params":{"protocolVersion":"2025-06-18"}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":2,"method":"ping"}
            {"jsonrpc":"2.0","id":3,"method":"tools/list"}
            {"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":4}}
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"miroworld_screenshot","arguments":{"native":true}}}
            """);
        using var writer = new StringWriter();
        var server = new McpStdioServer(reader, writer, (request, _) =>
        {
            Assert.Equal("screenshot", request.Operation);
            Assert.True(request.Arguments!.Value.GetProperty("native").GetBoolean());
            return Task.FromResult(new McpBridgeResponse(McpBridgeProtocol.Version, request.Id, true,
                Data: JsonSerializer.SerializeToElement(new { screenshot_id = "s_test" }), ImagePngBase64: "iVBORw0KGgo="));
        });
        await server.RunAsync();
        var replies = Replies(writer);
        Assert.Equal(4, replies.Length);
        Assert.Equal("init", replies[0].GetProperty("id").GetString());
        var init = replies[0].GetProperty("result");
        Assert.Equal("2025-06-18", init.GetProperty("protocolVersion").GetString());
        Assert.Equal("miroworld", init.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Empty(init.GetProperty("capabilities").GetProperty("tools").EnumerateObject());
        Assert.Empty(replies[1].GetProperty("result").EnumerateObject());
        var tools = replies[2].GetProperty("result").GetProperty("tools");
        Assert.Equal(new[] { "list_windows", "screenshot", "click", "double_click", "right_click", "mouse_move", "scroll", "drag", "type", "key" },
            tools.EnumerateArray().Select(t => t.GetProperty("name").GetString()!["miroworld_".Length..]));
        Assert.All(tools.EnumerateArray(), t => Assert.False(t.GetProperty("inputSchema").GetProperty("additionalProperties").GetBoolean()));
        var result = replies[3].GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        var content = result.GetProperty("content");
        Assert.Equal(2, content.GetArrayLength());
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        using var metadata = JsonDocument.Parse(content[0].GetProperty("text").GetString()!);
        Assert.Equal("s_test", metadata.RootElement.GetProperty("screenshot_id").GetString());
        Assert.Equal("image", content[1].GetProperty("type").GetString());
        Assert.Equal("image/png", content[1].GetProperty("mimeType").GetString());
        Assert.Equal("iVBORw0KGgo=", content[1].GetProperty("data").GetString());
    }

    [Fact]
    public async Task StdioReturnsStructuredHostNotRunningAndKeepsReadingAfterBadJson()
    {
        using var reader = new StringReader("""
            not json
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"miroworld_list_windows"}}
            """);
        using var writer = new StringWriter();
        var server = new McpStdioServer(reader, writer, (request, _) => Task.FromResult(
            new McpBridgeResponse(McpBridgeProtocol.Version, request.Id, false, "HOST_NOT_RUNNING", "Start the Host.", true)));
        await server.RunAsync();
        var replies = Replies(writer);
        Assert.Equal(-32700, replies[0].GetProperty("error").GetProperty("code").GetInt32());
        var result = replies[1].GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        var error = result.GetProperty("structuredContent");
        Assert.Equal("HOST_NOT_RUNNING", error.GetProperty("code").GetString());
        Assert.True(error.GetProperty("retryable").GetBoolean());
    }

    private static CuaCommandService FakeService(WindowInfo[] windows, Func<RpcRequest, RpcResponse> other, TimeProvider? clock = null) =>
        new((_, request, _) => Task.FromResult(request.Action == RpcAction.ListWindows
            ? RpcResponse.Ok(request.Id, new ListWindowsResult(windows)) : other(request)), clock);
    private static Task<McpBridgeResponse> Call(CuaCommandService service, string operation, object? args = null) =>
        service.HandleAsync(new(McpBridgeProtocol.Version, "test", operation, args is null ? null : JsonSerializer.SerializeToElement(args)), default);
    private static string OnlyListedId(McpBridgeResponse response)
    {
        Assert.True(response.Ok, response.ErrorMessage);
        var data = response.Data!.Value;
        Assert.Equal(1, data.GetProperty("count").GetInt32());
        return Assert.Single(data.GetProperty("windows").EnumerateArray()).GetProperty("window_id").GetString()!;
    }
    private static string ScreenshotId(McpBridgeResponse response) => response.Data!.Value.GetProperty("screenshot_id").GetString()!;
    private static JsonElement[] Replies(StringWriter writer) => writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => { using var document = JsonDocument.Parse(line); return document.RootElement.Clone(); }).ToArray();

    private sealed class TestClock : TimeProvider
    {
        public long Timestamp { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Timestamp;
    }
}
