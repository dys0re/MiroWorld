using System.Reflection;
using System.Text.Json;
using MiroWorld.Core;

namespace MiroWorld.Mcp;

public sealed class McpStdioServer(TextReader input, TextWriter output,
    Func<McpBridgeRequest, CancellationToken, Task<McpBridgeResponse>> dispatch)
{
    private const string ToolPrefix = "miroworld_";
    private static readonly Tool[] Tools =
    [
        new("list_windows", "List Agent-owned windows and their opaque window IDs.", Schema([], [])),
        new("screenshot", "Capture an Agent window as JPEG or PNG. Pixel coordinates are relative to the returned image.",
            Schema([WindowId(), ("max_width", Integer(320, 3840, 1280)), ("max_height", Integer(240, 2160, 800)),
                ("native", new { type = "boolean", @default = false, description = "Do not combine with max_width or max_height." }),
                ("format", new { type = "string", @enum = new[] { "jpeg", "png" }, @default = "jpeg", description = "Image format (jpeg is much smaller and faster for vision models; png is lossless)." })], [])),
        new("click", "Left-click a pixel in a recent screenshot.", PointerSchema()),
        new("double_click", "Double-click a pixel in a recent screenshot.", PointerSchema()),
        new("right_click", "Right-click a pixel in a recent screenshot.", PointerSchema()),
        new("mouse_move", "Move the pointer to a pixel in a recent screenshot.", PointerSchema()),
        new("scroll", "Scroll vertically or horizontally at a pixel in a recent screenshot.", PointerSchema(scroll: true)),
        new("drag", "Press, smoothly drag, and release between two pixels in a recent screenshot.",
            Schema([WindowId(), ("screenshot_id", String(64)), ("start_x", Integer(0)), ("start_y", Integer(0)),
                ("end_x", Integer(0)), ("end_y", Integer(0)), ("duration_ms", Integer(50, 1500, 350)),
                ("button", new { type = "string", @enum = new[] { "left", "right", "middle" }, @default = "left" })],
                ["screenshot_id", "start_x", "start_y", "end_x", "end_y"])),
        new("type", "Type Unicode text into the foreground Agent window.",
            Schema([WindowId(), ("text", String(4096))], ["text"])),
        new("key", "Send one key chord (e.g. Ctrl+Shift+S or Enter) to the foreground Agent window.",
            Schema([WindowId(), ("key", String(64))], ["key"]))
    ];

    public async Task RunAsync(CancellationToken ct = default)
    {
        while (await input.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            object? response;
            try
            {
                using var message = JsonDocument.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
                response = await HandleAsync(message.RootElement, ct).ConfigureAwait(false);
            }
            catch (JsonException) { response = RpcError(null, -32700, "Parse error"); }

            if (response is null) continue;
            await output.WriteLineAsync(JsonSerializer.Serialize(response).AsMemory(), ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<object?> HandleAsync(JsonElement message, CancellationToken ct)
    {
        if (message.ValueKind != JsonValueKind.Object)
            return RpcError(null, -32600, "Invalid request");
        var hasId = message.TryGetProperty("id", out var id);
        if ((hasId && id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null)) ||
            GetString(message, "jsonrpc") != "2.0" || GetString(message, "method") is not { } method)
            return RpcError(null, -32600, "Invalid request");
        if (!hasId) return null; // Includes notifications/initialized and notifications/cancelled.
        id = id.Clone(); // The request document is disposed before the response is written.

        message.TryGetProperty("params", out var parameters);
        if (parameters.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            return RpcError(id, -32602, "Expected a params object");

        switch (method)
        {
            case "initialize":
                return Result(id, new
                {
                    protocolVersion = GetString(parameters, "protocolVersion") ?? "2025-06-18",
                    capabilities = new { tools = new { } },
                    serverInfo = new
                    {
                        name = "miroworld",
                        version = typeof(McpStdioServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                            .InformationalVersion.Split('+')[0] ?? "0.0.0"
                    },
                    instructions = "Use Agent-owned windows only. List windows to get an ID, then take a fresh screenshot before using pixel coordinates. Keys and text require the target window family to be foreground."
                });
            case "ping":
                return Result(id, new { });
            case "tools/list":
                return Result(id, new { tools = Tools.Select(t => new { name = ToolPrefix + t.Operation, description = t.Description, inputSchema = t.InputSchema }) });
            case "tools/call":
                var name = GetString(parameters, "name");
                var tool = Tools.FirstOrDefault(t => ToolPrefix + t.Operation == name);
                if (tool is null) return RpcError(id, -32602, "Unknown or missing tool name");
                JsonElement? arguments = null;
                if (parameters.TryGetProperty("arguments", out var args))
                {
                    if (args.ValueKind != JsonValueKind.Object) return RpcError(id, -32602, "Expected an arguments object");
                    arguments = args.Clone(); // Dispatch receives a request independent of the parsed document.
                }
                return Result(id, await CallAsync(tool, arguments, ct).ConfigureAwait(false));
            default:
                return RpcError(id, -32601, "Method not found");
        }
    }

    private async Task<object> CallAsync(Tool tool, JsonElement? args, CancellationToken ct)
    {
        var request = new McpBridgeRequest(McpBridgeProtocol.Version, Guid.NewGuid().ToString("N"), tool.Operation, args);
        McpBridgeResponse response;
        try { response = await dispatch(request, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Console.Error.WriteLine($"MiroWorld MCP dispatch failed: {ex.Message}");
            return ToolError("BRIDGE_ERROR", "Could not complete the Host bridge request.", false);
        }
        if (response.Version != request.Version || response.Id != request.Id)
            return ToolError("BRIDGE_ERROR", "The Host bridge returned an invalid response.", false);
        if (!response.Ok)
            return ToolError(response.ErrorCode ?? "COMMAND_FAILED", response.ErrorMessage ?? "The Host rejected the command.", response.Retryable);

        var metadata = response.Data?.GetRawText() ?? "{}";
        List<object> content = [new { type = "text", text = metadata }];
        if (tool.Operation == "screenshot")
        {
            if (string.IsNullOrEmpty(response.ImagePngBase64))
                return ToolError("BRIDGE_ERROR", "The Host bridge returned no screenshot image.", false);
            content.Add(new { type = "image", mimeType = response.ImageMimeType ?? "image/png", data = response.ImagePngBase64 });
        }
        return new { content, isError = false };
    }

    private static object ToolError(string code, string message, bool retryable)
    {
        var error = new { code, message, retryable };
        return new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(error) } }, structuredContent = error, isError = true };
    }

    private static string? GetString(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    private static object Result(JsonElement id, object result) => new { jsonrpc = "2.0", id, result };
    private static object RpcError(JsonElement? id, int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };

    private static object PointerSchema(bool scroll = false)
    {
        List<(string, object)> properties = [WindowId(), ("screenshot_id", String(64)), ("x", Integer(0)), ("y", Integer(0))];
        if (scroll)
        {
            properties.Add(("direction", new { type = "string", @enum = new[] { "up", "down", "left", "right" } }));
            properties.Add(("amount", Integer(1, 20, 3)));
        }
        return Schema(properties, scroll ? ["screenshot_id", "x", "y", "direction"] : ["screenshot_id", "x", "y"]);
    }

    private static (string, object) WindowId() => ("window_id", new
    {
        type = "string", minLength = 1, maxLength = 64,
        description = "Opaque ID from list_windows. For pointer actions, must match the screenshot. Otherwise omit only when exactly one Agent window is available."
    });
    private static object String(int limit) => new { type = "string", minLength = 1, maxLength = limit };
    private static object Integer(int min) => new { type = "integer", minimum = min };
    private static object Integer(int min, int max, int fallback) => new { type = "integer", minimum = min, maximum = max, @default = fallback };
    private static object Schema(IEnumerable<(string Name, object Schema)> fields, string[] required) =>
        new { type = "object", properties = fields.ToDictionary(p => p.Name, p => p.Schema), required, additionalProperties = false };
    private sealed record Tool(string Operation, string Description, object InputSchema);
}
