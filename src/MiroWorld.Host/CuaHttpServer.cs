using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiroWorld.Core;

namespace MiroWorld.Host;

public sealed class CuaHttpServer : IDisposable
{
    private const int MaxBodyBytes = 32 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter<OwnerRole>(allowIntegerValues: false) }
    };
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Func<RpcRequest, CancellationToken, Task<RpcResponse>> send;
    private readonly byte[] authorization;
    private readonly ConcurrentDictionary<long, ScreenshotGeometry> screenshots = new();
    private int disposed;

    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    public Uri Address { get; }
    public Task Completion { get; }

    public CuaHttpServer(Func<RpcRequest, CancellationToken, Task<RpcResponse>> send, int? port = null)
    {
        this.send = send ?? throw new ArgumentNullException(nameof(send));
        if (port is null && Environment.GetEnvironmentVariable("MIROWORLD_CUA_PORT") is { } configured)
        {
            if (!int.TryParse(configured, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                throw new ArgumentException("MIROWORLD_CUA_PORT must be an integer from 1 to 65535.");
            port = parsed;
        }
        if (port is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        authorization = Encoding.UTF8.GetBytes("Bearer " + Token);
        try
        {
            var dynamicPort = port is null or 0;
            for (var attempt = 0; ; attempt++)
            {
                Address = new Uri($"http://127.0.0.1:{(dynamicPort ? ChoosePort() : port!.Value)}/");
                listener.Prefixes.Clear();
                listener.Prefixes.Add(Address.AbsoluteUri);
                try { listener.Start(); break; }
                catch (HttpListenerException) when (dynamicPort && attempt < 7) { }
            }
        }
        catch
        {
            listener.Close();
            stop.Dispose();
            throw;
        }
        Completion = ServeAsync(stop.Token);
    }

    private static int ChoosePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private async Task ServeAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception ex) when (stopping.IsCancellationRequested && ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            { break; }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            try { await HandleAsync(context, deadline.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException or OperationCanceledException)
            { context.Response.Abort(); }
            finally { context.Response.Close(); }
        }
        screenshots.Clear();
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken token)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers[HttpResponseHeader.CacheControl] = "no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.Headers["Authorization"] ?? ""), authorization))
        {
            response.StatusCode = 401;
            response.Headers[HttpResponseHeader.WwwAuthenticate] = "Bearer";
            return;
        }

        var path = request.Url?.AbsolutePath.Split('/') ?? [];
        RpcRequest command;
        if (path is ["", "windows"] && request.HttpMethod == "GET")
            command = RpcRequest.Create(RpcAction.ListWindows);
        else if (path is ["", "windows", var handle, var operation] &&
            ((operation == "screenshot" && request.HttpMethod == "GET") || (operation == "action" && request.HttpMethod == "POST")))
        {
            if (!long.TryParse(handle, NumberStyles.None, CultureInfo.InvariantCulture, out var hwnd) || hwnd <= 0)
            {
                await ErrorAsync(response, 400, "A positive decimal HWND is required.", token).ConfigureAwait(false);
                return;
            }
            if (operation == "screenshot")
                command = RpcRequest.Create(RpcAction.CaptureWindowPng, hwnd: hwnd, actor: OwnerRole.Agent);
            else
            {
                var input = await ReadActionAsync(request, token).ConfigureAwait(false);
                if (input is null)
                {
                    await ErrorAsync(response, 400, "Invalid action parameters.", token).ConfigureAwait(false);
                    return;
                }
                if (screenshots.TryGetValue(hwnd, out var geometry))
                    input = TranslateActionRequest(input, geometry);
                command = RpcRequest.Create(RpcAction.SendWindowInput, hwnd: hwnd, input: input);
            }
        }
        else
        {
            await ErrorAsync(response, 404, "Endpoint not found.", token).ConfigureAwait(false);
            return;
        }

        RpcResponse reply;
        try
        {
            reply = await send(command, token).ConfigureAwait(false);
            if (reply.Success && command.Input is { Kind: InputEventKind.KeyDown } press)
            {
                // Treat HTTP key as a tap; the agent arbitrates the release separately.
                reply = await send(RpcRequest.Create(RpcAction.SendWindowInput, hwnd: command.Hwnd,
                    input: press with { Kind = InputEventKind.KeyUp }), token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception or JsonException)
        {
            token.ThrowIfCancellationRequested();
            await ErrorAsync(response, 503, "Child Agent unavailable.", token).ConfigureAwait(false);
            return;
        }
        if (!reply.Success)
        {
            var error = reply.Error ?? "Agent rejected the command.";
            var status = error.StartsWith("CONFLICT:", StringComparison.Ordinal) ? 409 :
                error.StartsWith("NOT_FOUND:", StringComparison.Ordinal) ||
                error.StartsWith("WINDOW_GONE:", StringComparison.Ordinal) ? 404 :
                error.StartsWith("INVALID:", StringComparison.Ordinal) ? 400 : 422;
            if (status == 404 && command.Hwnd is { } hwnd)
                screenshots.TryRemove(hwnd, out _);
            await ErrorAsync(response, status, error, token).ConfigureAwait(false);
            return;
        }
        try
        {
            if (command.Action == RpcAction.CaptureWindowPng)
            {
                var image = reply.ReadResult<CaptureWindowPngResult>();
                if (image.Hwnd != command.Hwnd || image.PngBase64 is null ||
                    image.AnchorOffsetX < 0 || image.AnchorOffsetX >= image.Width ||
                    image.AnchorOffsetY < 0 || image.AnchorOffsetY >= image.Height)
                    throw new InvalidDataException("Invalid screenshot result.");
                var png = Convert.FromBase64String(image.PngBase64);
                // Keep the existing PNG response unless the client explicitly requests JSON.
                if (request.AcceptTypes?.Contains("application/json", StringComparer.OrdinalIgnoreCase) == true)
                    await WriteJsonAsync(response, 200, new { image.Hwnd, image.Width, image.Height, image.PngBase64,
                        image.AnchorOffsetX, image.AnchorOffsetY }, token).ConfigureAwait(false);
                else
                    await WriteAsync(response, 200, "image/png", png, token).ConfigureAwait(false);
                screenshots[image.Hwnd] = new(image.Width, image.Height, image.AnchorOffsetX, image.AnchorOffsetY,
                    image.HasExpandedBounds);
            }
            else if (command.Action == RpcAction.ListWindows)
                await WriteJsonAsync(response, 200, reply.ReadResult<ListWindowsResult>(), token).ConfigureAwait(false);
            else
                await WriteJsonAsync(response, 200, reply.ReadResult<SendWindowInputResult>(), token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException)
        {
            await ErrorAsync(response, 502, "Invalid child Agent reply.", token).ConfigureAwait(false);
        }
    }

    private static async Task<WindowInputEvent?> ReadActionAsync(HttpListenerRequest request, CancellationToken token)
    {
        if (request.ContentLength64 > MaxBodyBytes)
            return null;
        var buffer = new byte[MaxBodyBytes + 1];
        var count = await request.InputStream.ReadAtLeastAsync(buffer, buffer.Length, false, token).ConfigureAwait(false);
        if (count == buffer.Length)
            return null;
        ActionBody? body;
        try { body = JsonSerializer.Deserialize<ActionBody>(buffer.AsSpan(0, count), Json); }
        catch (JsonException) { return null; }
        if (body is null || (body.Nx is not null && body.NormX is not null) ||
            (body.Ny is not null && body.NormY is not null))
            return null;
        var nx = body.Nx ?? body.NormX;
        var ny = body.Ny ?? body.NormY;
        if (nx is < 0 or > 1 || ny is < 0 or > 1)
            return null;
        InputEventKind? kind = body.Action switch
        {
            "click" => InputEventKind.Click,
            "double_click" => InputEventKind.DoubleClick,
            "type" => InputEventKind.TextInput,
            "key" => InputEventKind.KeyDown,
            "mouse_down" => InputEventKind.MouseDown,
            "mouse_up" => InputEventKind.MouseUp,
            "mouse_move" => InputEventKind.MouseMove,
            "scroll" or "wheel" => InputEventKind.MouseWheel,
            _ => null
        };
        if (kind is null || (kind is InputEventKind.Click or InputEventKind.DoubleClick && body.X is null && nx is null))
            return null;
        MouseButtonKind? button = body.Button switch
        {
            "left" => MouseButtonKind.Left,
            "right" => MouseButtonKind.Right,
            "middle" => MouseButtonKind.Middle,
            _ => null
        };
        if (body.Button is not null && button is null)
            return null;
        var input = new WindowInputEvent(kind.Value, OwnerRole.Agent, nx, ny, body.X, body.Y,
            button, body.WheelDelta, body.VirtualKey, body.Text);
        return input.IsValid() ? input : null;
    }

    internal readonly record struct ScreenshotGeometry(int Width, int Height, int AnchorOffsetX, int AnchorOffsetY,
        bool HasExpandedBounds = false);

    internal static WindowInputEvent TranslateActionRequest(WindowInputEvent input, ScreenshotGeometry geometry)
    {
        if (input.Kind is not (InputEventKind.Click or InputEventKind.DoubleClick or InputEventKind.MouseDown or
            InputEventKind.MouseUp or InputEventKind.MouseMove or InputEventKind.MouseWheel) ||
            (!geometry.HasExpandedBounds && geometry.AnchorOffsetX == 0 && geometry.AnchorOffsetY == 0))
            return input;

        if (input.X is int x && input.Y is int y)
            return input with { X = SubtractOffset(x, geometry.AnchorOffsetX), Y = SubtractOffset(y, geometry.AnchorOffsetY),
                NormX = null, NormY = null };
        if (input.NormX is double nx && input.NormY is double ny)
            return input with
            {
                X = (int)Math.Round(Math.Clamp(nx, 0, 1) * Math.Max(1, geometry.Width - 1)) - geometry.AnchorOffsetX,
                Y = (int)Math.Round(Math.Clamp(ny, 0, 1) * Math.Max(1, geometry.Height - 1)) - geometry.AnchorOffsetY,
                NormX = null,
                NormY = null
            };
        return input;
    }

    private static int SubtractOffset(int pixel, int offset) => (int)Math.Max(int.MinValue, (long)pixel - offset);

    private sealed record ActionBody(string? Action, int? X, int? Y, double? NormX, double? NormY,
        string? Button, string? Text, ushort VirtualKey, int WheelDelta, double? Nx, double? Ny);

    private static Task ErrorAsync(HttpListenerResponse response, int status, string error, CancellationToken token) =>
        WriteJsonAsync(response, status, new { error }, token);

    private static Task WriteJsonAsync<T>(HttpListenerResponse response, int status, T value, CancellationToken token) =>
        WriteAsync(response, status, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(value, Json), token);

    private static async Task WriteAsync(HttpListenerResponse response, int status, string contentType, byte[] data, CancellationToken token)
    {
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength64 = data.Length;
        await response.OutputStream.WriteAsync(data, token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        stop.Cancel();
        listener.Close();
        stop.Dispose();
    }
}
