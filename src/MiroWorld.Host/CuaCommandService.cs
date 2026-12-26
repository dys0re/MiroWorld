using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using MiroWorld.Core;

namespace MiroWorld.Host;

internal sealed record CuaWindowTarget(long SessionGeneration, long Hwnd, int Pid);
internal sealed record CuaScreenshotContext(string WindowId, CuaWindowTarget Target, long Timestamp,
    int ImageWidth, int ImageHeight, int NativeWidth, int NativeHeight, int AnchorOffsetX, int AnchorOffsetY);

internal sealed class CuaCommandService(
    Func<long, RpcRequest, CancellationToken, Task<RpcResponse>> send, TimeProvider? clock = null,
    Func<int, CancellationToken, Task>? delay = null)
{
    private const int ScreenshotCapacity = 64;
    private static readonly TimeSpan ScreenshotLifetime = TimeSpan.FromSeconds(60);
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly SemaphoreSlim pointerGate = new(1, 1);
    private readonly Dictionary<string, CuaWindowTarget> windows = new(StringComparer.Ordinal);
    private readonly Dictionary<CuaWindowTarget, string> windowIds = new();
    private readonly Dictionary<string, CuaScreenshotContext> screenshots = new(StringComparer.Ordinal);
    private long generation;

    internal bool IsCurrentGeneration(long expected) => Interlocked.Read(ref generation) == expected;

    public void InvalidateAll()
    {
        lock (gate)
        {
            Interlocked.Increment(ref generation);
            windows.Clear();
            windowIds.Clear();
            screenshots.Clear();
        }
    }

    public async Task<McpBridgeResponse> HandleAsync(McpBridgeRequest req, CancellationToken ct)
    {
        if (req.Version != McpBridgeProtocol.Version || string.IsNullOrWhiteSpace(req.Id) || req.Id.Length > 128)
            return Error(req, "INVALID_REQUEST", "Invalid bridge version or request ID.");

        var current = Interlocked.Read(ref generation);
        try
        {
            ct.ThrowIfCancellationRequested();
            var args = new Arguments(req.Arguments);
            switch (req.Operation)
            {
                case "list_windows":
                    args.Allow();
                    var visible = await ListAgentWindowsAsync(current, ct).ConfigureAwait(false);
                    lock (gate)
                    {
                        RequireGeneration(current);
                        var listed = visible.Select(w => new
                        {
                            window_id = GetWindowId(new(current, w.Hwnd, w.Pid)),
                            title = w.Title, process_name = w.ProcessName, width = w.Width, height = w.Height
                        }).ToArray();
                        return Ok(req, new { windows = listed, count = listed.Length });
                    }
                case "screenshot":
                    args.Allow("window_id", "max_width", "max_height", "native", "format");
                    return await ScreenshotAsync(req, args, current, ct).ConfigureAwait(false);
                case "click" or "double_click" or "right_click" or "mouse_move" or "scroll" or "drag":
                    await pointerGate.WaitAsync(ct).ConfigureAwait(false);
                    try { return await PointerAsync(req, args, current, ct).ConfigureAwait(false); }
                    finally { pointerGate.Release(); }
                case "type" or "key":
                    var field = req.Operation == "type" ? "text" : "key";
                    args.Allow("window_id", field);
                    WindowInputEvent input;
                    if (field == "text")
                        input = new(InputEventKind.TextInput, OwnerRole.Agent, Text: args.String(field, 4096, required: true));
                    else
                    {
                        if (!KeyChordParser.TryParse(args.KeySpec(), out var key, out var modifiers, out var reason))
                            throw new CommandError("UNSUPPORTED_KEY", reason);
                        input = new(InputEventKind.KeyChord, OwnerRole.Agent, VirtualKey: key, Modifiers: modifiers);
                    }
                    var (_, target) = await ResolveWindowAsync(args.String("window_id", 64), current, ct).ConfigureAwait(false);
                    return await SendInputAsync(req, target, input, ct).ConfigureAwait(false);
                default:
                    return Error(req, "UNSUPPORTED_OPERATION", "This operation is not available over the MCP bridge.");
            }
        }
        catch (CommandError ex) { return Error(req, ex.Code, ex.Message, ex.Retryable); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return Error(req, "SESSION_NOT_READY", "The child session is not ready. Reconnect and try again.", true);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException or ExternalException or FormatException)
        {
            return Error(req, "COMMAND_FAILED", "The child response could not be processed.");
        }
    }

    private async Task<McpBridgeResponse> ScreenshotAsync(McpBridgeRequest req, Arguments args, long current, CancellationToken ct)
    {
        var mimeType = args.String("format", errorCode: "INVALID_ARGUMENTS") switch
        {
            null or "jpeg" => "image/jpeg",
            "png" => "image/png",
            _ => throw new CommandError("INVALID_ARGUMENTS", "format must be jpeg or png.")
        };
        var native = args.Boolean("native");
        if (native && (args.Has("max_width") || args.Has("max_height")))
            throw Invalid("native cannot be combined with max_width or max_height.");
        var maxWidth = args.Integer("max_width", 320, 3840, 1280);
        var maxHeight = args.Integer("max_height", 240, 2160, 800);
        var (windowId, target) = await ResolveWindowAsync(args.String("window_id", 64), current, ct).ConfigureAwait(false);
        var result = (await SendAsync(current, RpcRequest.Create(RpcAction.CaptureWindowPng,
            hwnd: target.Hwnd, targetPid: target.Pid, actor: OwnerRole.Agent), ct).ConfigureAwait(false)).ReadResult<CaptureWindowPngResult>();
        if (result.Hwnd != target.Hwnd || result.Width <= 0 || result.Height <= 0)
            throw new InvalidDataException("Invalid screenshot dimensions or target.");
        var (width, height, image) = EncodeImage(result, native ? result.Width : maxWidth,
            native ? result.Height : maxHeight, mimeType);
        if (image.Length > McpBridgeProtocol.MaxResponseBytes - 4096)
            return Error(req, "IMAGE_TOO_LARGE", "The screenshot exceeds the bridge limit. Request smaller dimensions.");

        lock (gate)
        {
            RequireGeneration(current);
            RemoveExpiredScreenshots();
            if (screenshots.Count >= ScreenshotCapacity)
                screenshots.Remove(screenshots.MinBy(pair => pair.Value.Timestamp).Key);
            var screenshotId = $"s_{Guid.NewGuid():N}";
            screenshots.Add(screenshotId, new(windowId, target, time.GetTimestamp(), width, height,
                result.Width, result.Height, result.AnchorOffsetX, result.AnchorOffsetY));
            return Ok(req, new
            {
                screenshot_id = screenshotId, window_id = windowId, image_width = width, image_height = height,
                native_width = result.Width, native_height = result.Height, anchor_offset_x = result.AnchorOffsetX,
                anchor_offset_y = result.AnchorOffsetY, has_expanded_bounds = result.HasExpandedBounds, mime_type = mimeType
            }, image, mimeType);
        }
    }

    private async Task<McpBridgeResponse> PointerAsync(McpBridgeRequest req, Arguments args, long current, CancellationToken ct)
    {
        var scroll = req.Operation == "scroll";
        var drag = req.Operation == "drag";
        args.Allow(req.Operation switch
        {
            "drag" => ["screenshot_id", "window_id", "start_x", "start_y", "end_x", "end_y", "duration_ms", "button"],
            "scroll" => ["screenshot_id", "window_id", "x", "y", "direction", "amount"],
            _ => ["screenshot_id", "window_id", "x", "y"]
        });
        var id = args.String("screenshot_id", 64, required: true)!;
        var windowId = args.String("window_id", 64);
        CuaScreenshotContext context;
        CuaWindowTarget target;
        lock (gate)
        {
            RemoveExpiredScreenshots();
            if (!IsCurrentGeneration(current) || !screenshots.TryGetValue(id, out context!) ||
                context.Target.SessionGeneration != current || (windowId is not null && windowId != context.WindowId))
                return Error(req, "STALE_SCREENSHOT", "Take a fresh screenshot of the target window.");
            target = SelectWindow(windowId, windows, context.Target, [], current);
        }
        (int X, int Y) MapPoint(string x, string y) => MapImagePointToWindow(
            args.Integer(x, 0, context.ImageWidth - 1), args.Integer(y, 0, context.ImageHeight - 1),
            context.ImageWidth, context.ImageHeight, context.NativeWidth, context.NativeHeight,
            context.AnchorOffsetX, context.AnchorOffsetY);

        if (drag)
        {
            var start = MapPoint("start_x", "start_y");
            var end = MapPoint("end_x", "end_y");
            var durationMs = args.Integer("duration_ms", 50, 1500, 350);
            var button = args.String("button") switch
            {
                null or "left" => MouseButtonKind.Left,
                "right" => MouseButtonKind.Right,
                "middle" => MouseButtonKind.Middle,
                _ => throw Invalid("button must be left, right, or middle.")
            };
            await DragAsync(target, start, end, durationMs, button, ct).ConfigureAwait(false);
            return Ok(req, new { executed = true });
        }

        var (windowX, windowY) = MapPoint("x", "y");
        var kind = req.Operation switch
        {
            "double_click" => InputEventKind.DoubleClick,
            "mouse_move" => InputEventKind.MouseMove,
            _ => InputEventKind.Click
        };
        var delta = 0;
        if (scroll)
        {
            var (wheel, direction) = args.String("direction") switch
            {
                "up" => (InputEventKind.MouseWheel, 120),
                "down" => (InputEventKind.MouseWheel, -120),
                "right" => (InputEventKind.MouseHWheel, 120),
                "left" => (InputEventKind.MouseHWheel, -120),
                _ => throw Invalid("direction must be up, down, left, or right.")
            };
            kind = wheel;
            delta = direction * args.Integer("amount", 1, 20, 3);
        }
        return await SendInputAsync(req, target, new(kind, OwnerRole.Agent, X: windowX, Y: windowY,
            Button: kind is InputEventKind.Click or InputEventKind.DoubleClick
                ? req.Operation == "right_click" ? MouseButtonKind.Right : MouseButtonKind.Left : null, WheelDelta: delta), ct).ConfigureAwait(false);
    }

    private async Task DragAsync(CuaWindowTarget target, (int X, int Y) start, (int X, int Y) end,
        int durationMs, MouseButtonKind button, CancellationToken ct)
    {
        async Task SendStepAsync(InputEventKind kind, (int X, int Y) point, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!await ExecuteInputAsync(target, new(kind, OwnerRole.Agent, X: point.X, Y: point.Y,
                Button: kind == InputEventKind.MouseMove ? null : button), token).ConfigureAwait(false))
                throw new CommandError("COMMAND_FAILED", $"The child did not execute {kind}.");
        }

        var points = BuildDragPoints(start.X, start.Y, end.X, end.Y, durationMs);
        var stepDelayMs = durationMs / points.Length;
        await SendStepAsync(InputEventKind.MouseDown, start, ct).ConfigureAwait(false);
        var lastPoint = start;
        var movesCompleted = false;
        try
        {
            foreach (var point in points)
            {
                await (delay?.Invoke(stepDelayMs, ct) ?? Task.Delay(stepDelayMs, ct)).ConfigureAwait(false);
                await SendStepAsync(InputEventKind.MouseMove, point, ct).ConfigureAwait(false);
                lastPoint = point;
            }
            ct.ThrowIfCancellationRequested();
            movesCompleted = true;
        }
        finally
        {
            // Release independently of the caller's cancellation, without masking a failed move.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await SendStepAsync(InputEventKind.MouseUp, lastPoint, cleanup.Token)
                    .WaitAsync(cleanup.Token).ConfigureAwait(false);
            }
            catch (Exception) when (!movesCompleted) { }
        }
    }

    internal static (int X, int Y)[] BuildDragPoints(int startX, int startY, int endX, int endY, int durationMs)
    {
        var steps = Math.Clamp(durationMs / 25, 2, 30);
        var points = new (int X, int Y)[steps];
        for (var i = 1; i < steps; i++)
        {
            var fraction = (double)i / steps;
            points[i - 1] = ((int)Math.Round(startX + (endX - (double)startX) * fraction),
                (int)Math.Round(startY + (endY - (double)startY) * fraction));
        }
        points[^1] = (endX, endY);
        return points;
    }

    private async Task<McpBridgeResponse> SendInputAsync(McpBridgeRequest req, CuaWindowTarget target, WindowInputEvent input, CancellationToken ct) =>
        Ok(req, new { executed = await ExecuteInputAsync(target, input, ct).ConfigureAwait(false) });

    private async Task<bool> ExecuteInputAsync(CuaWindowTarget target, WindowInputEvent input, CancellationToken ct)
    {
        var response = await SendAsync(target.SessionGeneration, RpcRequest.Create(RpcAction.SendWindowInput,
            hwnd: target.Hwnd, targetPid: target.Pid, input: input), ct).ConfigureAwait(false);
        return response.ReadResult<SendWindowInputResult>().Executed;
    }

    private async Task<WindowInfo[]> ListAgentWindowsAsync(long current, CancellationToken ct) =>
        (await SendAsync(current, RpcRequest.Create(RpcAction.ListWindows), ct).ConfigureAwait(false))
            .ReadResult<ListWindowsResult>().Windows.Where(w => w.Owner == OwnerRole.Agent).ToArray();

    private async Task<(string Id, CuaWindowTarget Target)> ResolveWindowAsync(string? id, long current, CancellationToken ct)
    {
        WindowInfo[] candidates = id is null ? await ListAgentWindowsAsync(current, ct).ConfigureAwait(false) : [];
        lock (gate)
        {
            RequireGeneration(current);
            var target = SelectWindow(id, windows, null, candidates, current);
            return (id ?? GetWindowId(target), target);
        }
    }

    // Callers validate screenshot freshness and consistency before passing a bound target.
    internal static CuaWindowTarget SelectWindow(string? id, IReadOnlyDictionary<string, CuaWindowTarget> known,
        CuaWindowTarget? screenshotTarget, IReadOnlyList<WindowInfo> candidates, long current) =>
        id is not null ? known.TryGetValue(id, out var target) && target.SessionGeneration == current
            ? target : throw new CommandError("WINDOW_GONE", "Unknown window ID. List Agent windows again.")
        : screenshotTarget ?? (candidates.Count switch
        {
            0 => throw new CommandError("NO_AGENT_WINDOWS", "No Agent-owned windows are available."),
            1 => new CuaWindowTarget(current, candidates[0].Hwnd, candidates[0].Pid),
            _ => throw new CommandError("AMBIGUOUS_WINDOW", "List Agent windows and supply a window_id.")
        });

    private string GetWindowId(CuaWindowTarget target)
    {
        if (windowIds.TryGetValue(target, out var id)) return id;
        id = $"w_{Guid.NewGuid():N}";
        windowIds.Add(target, id);
        windows.Add(id, target);
        return id;
    }

    private void RemoveExpiredScreenshots()
    {
        var now = time.GetTimestamp();
        foreach (var id in screenshots.Where(p => time.GetElapsedTime(p.Value.Timestamp, now) >= ScreenshotLifetime).Select(p => p.Key).ToArray())
            screenshots.Remove(id);
    }

    private async Task<RpcResponse> SendAsync(long current, RpcRequest request, CancellationToken ct)
    {
        RequireGeneration(current);
        var response = await send(current, request, ct).ConfigureAwait(false);
        RequireGeneration(current);
        if (response.Success) return response;
        var error = response.Error ?? "The child rejected the command.";
        var code = error switch
        {
            _ when error.StartsWith("CONFLICT:", StringComparison.Ordinal) => "HUMAN_CONTROL",
            _ when error.StartsWith("WINDOW_GONE:", StringComparison.Ordinal) || error.StartsWith("NOT_FOUND:", StringComparison.Ordinal) => "WINDOW_GONE",
            _ when error.Contains("Target window family is not foreground", StringComparison.Ordinal) ||
                error.Contains("Target foreground changed", StringComparison.Ordinal) => "NOT_FOREGROUND",
            _ when error.StartsWith("MCP_DISABLED:", StringComparison.Ordinal) => "MCP_DISABLED",
            _ when error.StartsWith("HOST_UPDATING:", StringComparison.Ordinal) => "HOST_UPDATING",
            _ when error.StartsWith("SESSION_NOT_READY:", StringComparison.Ordinal) => "SESSION_NOT_READY",
            _ when error.StartsWith("WINDOW_HIDDEN:", StringComparison.Ordinal) => "WINDOW_HIDDEN",
            _ => "COMMAND_FAILED"
        };
        throw new CommandError(code, error, code is "HOST_UPDATING" or "SESSION_NOT_READY" or "WINDOW_HIDDEN" or "NOT_FOREGROUND");
    }

    private void RequireGeneration(long current)
    {
        if (!IsCurrentGeneration(current)) throw new CommandError("SESSION_NOT_READY", "The child session changed. List windows again.", true);
    }

    internal static (int WindowX, int WindowY) MapImagePointToWindow(int x, int y, int imageW, int imageH,
        int nativeW, int nativeH, int anchorOffsetX, int anchorOffsetY)
    {
        var nativeX = imageW <= 1 ? 0 : (int)Math.Round(x * (nativeW - 1d) / (imageW - 1));
        var nativeY = imageH <= 1 ? 0 : (int)Math.Round(y * (nativeH - 1d) / (imageH - 1));
        return (nativeX - anchorOffsetX, nativeY - anchorOffsetY);
    }

    private static (int Width, int Height, string Image) EncodeImage(CaptureWindowPngResult source, int maxWidth, int maxHeight, string mimeType)
    {
        var scale = Math.Min(1d, Math.Min((double)maxWidth / source.Width, (double)maxHeight / source.Height));
        if (scale >= 1 && mimeType == "image/png") return (source.Width, source.Height, source.PngBase64);
        var width = Math.Max(1, (int)Math.Round(source.Width * scale));
        var height = Math.Max(1, (int)Math.Round(source.Height * scale));
        using var bytes = new MemoryStream(Convert.FromBase64String(source.PngBase64));
        using var original = new Bitmap(bytes);
        if (original.Width != source.Width || original.Height != source.Height)
            throw new InvalidDataException("PNG dimensions did not match capture metadata.");
        using var resized = scale < 1 ? new Bitmap(width, height, PixelFormat.Format32bppPArgb) : null;
        if (resized is not null)
        {
            using var graphics = Graphics.FromImage(resized);
            using var attributes = new ImageAttributes();
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            attributes.SetWrapMode(WrapMode.TileFlipXY);
            graphics.DrawImage(original, new Rectangle(0, 0, width, height), 0, 0, original.Width, original.Height, GraphicsUnit.Pixel, attributes);
        }
        var image = resized ?? original;
        using var encoded = new MemoryStream();
        if (mimeType == "image/jpeg")
        {
            var codec = ImageCodecInfo.GetImageEncoders().First(encoder => encoder.FormatID == ImageFormat.Jpeg.Guid);
            using var parameters = new EncoderParameters(1);
            parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
            image.Save(encoded, codec, parameters);
        }
        else
        {
            image.Save(encoded, ImageFormat.Png);
        }
        return (width, height, Convert.ToBase64String(encoded.GetBuffer(), 0, (int)encoded.Length));
    }

    private static McpBridgeResponse Ok<T>(McpBridgeRequest req, T data, string? image = null, string? mimeType = null) =>
        new(McpBridgeProtocol.Version, req.Id, true, Data: JsonSerializer.SerializeToElement(data),
            ImagePngBase64: image, ImageMimeType: mimeType);

    internal static McpBridgeResponse Error(McpBridgeRequest req, string code, string message, bool retryable = false) =>
        new(McpBridgeProtocol.Version, req.Id, false, code, message, retryable);

    private static CommandError Invalid(string message) => new("INVALID_ARGUMENT", message);
    internal sealed class CommandError(string code, string message, bool retryable = false) : Exception(message)
    {
        internal string Code { get; } = code;
        internal bool Retryable { get; } = retryable;
    }

    private sealed class Arguments
    {
        private readonly Dictionary<string, JsonElement> values = new(StringComparer.Ordinal);

        public Arguments(JsonElement? element)
        {
            if (element is null) return;
            if (element.Value.ValueKind != JsonValueKind.Object) throw Invalid("arguments must be an object.");
            foreach (var property in element.Value.EnumerateObject())
                if (!values.TryAdd(property.Name, property.Value)) throw Invalid("Duplicate argument.");
        }

        public void Allow(params string[] names)
        {
            if (values.Keys.Any(name => !names.Contains(name, StringComparer.Ordinal))) throw Invalid("Unknown argument.");
        }

        public string? KeySpec() => values.TryGetValue("key", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        public bool Has(string name) => values.ContainsKey(name);
        public string? String(string name, int maxLength = int.MaxValue, bool required = false, string errorCode = "INVALID_ARGUMENT")
        {
            if (!values.TryGetValue(name, out var value) && !required) return null;
            if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } s && s.Length <= maxLength) return s;
            throw new CommandError(errorCode, $"{name} must be a non-empty string within its length limit.");
        }

        public int Integer(string name, int min, int max, int? defaultValue = null)
        {
            if (!values.TryGetValue(name, out var value) && defaultValue is { } fallback) return fallback;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= min && n <= max) return n;
            throw Invalid($"{name} must be an integer from {min} to {max}.");
        }

        public bool Boolean(string name) => !values.TryGetValue(name, out var value) ? false : value.ValueKind switch
        {
            JsonValueKind.True => true, JsonValueKind.False => false, _ => throw Invalid($"{name} must be a boolean.")
        };
    }
}
