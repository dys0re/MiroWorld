using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiroWorld.Core;

public enum RpcAction { Handshake, Heartbeat, LaunchApp, Shutdown, ListWindows, StartProjection, StopProjection, SetWindowOwner, SetInputOwner, SendWindowInput, ResizeWindow, CaptureWindowPng, GetWindowIcon, LaunchTarget }

public enum InputEventKind { MouseMove, MouseDown, MouseUp, MouseWheel, KeyDown, KeyUp, TextInput, Click, DoubleClick }
public enum MouseButtonKind { Left, Right, Middle }

public sealed record WindowInputEvent([property: JsonRequired] InputEventKind Kind, [property: JsonRequired] OwnerRole Actor,
    double? NormX = null, double? NormY = null, int? X = null, int? Y = null, MouseButtonKind? Button = null,
    int WheelDelta = 0, ushort VirtualKey = 0, string? Text = null)
{
    public bool IsValid() => Enum.IsDefined(Kind) && Enum.IsDefined(Actor) &&
        (Button is null || Enum.IsDefined(Button.Value)) && (X is null) == (Y is null) &&
        (NormX is null) == (NormY is null) &&
        (NormX is null || double.IsFinite(NormX.Value) && double.IsFinite(NormY!.Value)) &&
        (Kind switch
        {
            InputEventKind.KeyDown or InputEventKind.KeyUp => VirtualKey is > 0 and < 255,
            InputEventKind.TextInput => Text is { Length: > 0 and <= 4096 },
            InputEventKind.MouseWheel => WheelDelta != 0,
            _ => true
        });
}

public sealed record SendWindowInputResult(long Hwnd, bool Executed);
public sealed record ResizeWindowResult(long Hwnd, int Width, int Height);
public sealed record GetWindowIconResult(long Hwnd, string? IconPngBase64);
public sealed record CaptureWindowPngResult(long Hwnd, int Width, int Height, string PngBase64,
    int AnchorOffsetX = 0, int AnchorOffsetY = 0, bool HasExpandedBounds = false);

public sealed record RpcRequest([property: JsonRequired] Guid Id,
    [property: JsonRequired] RpcAction Action, string? AppKey = null, long? Hwnd = null, OwnerRole? Owner = null, WindowInputEvent? Input = null, int? Width = null, int? Height = null, int? TargetPid = null, string? TargetPath = null,
    string? TargetArguments = null, string? WorkingDirectory = null)
{
    public static RpcRequest Create(RpcAction action, string? appKey = null, long? hwnd = null, OwnerRole? owner = null, WindowInputEvent? input = null, int? width = null, int? height = null, int? targetPid = null) =>
        new(Guid.NewGuid(), action, appKey, hwnd, owner, input, width, height, targetPid);

    public static RpcRequest CreateLaunchTarget(string targetPath, string? arguments = null, string? workingDirectory = null) =>
        new(Guid.NewGuid(), RpcAction.LaunchTarget, TargetPath: targetPath, TargetArguments: arguments, WorkingDirectory: workingDirectory);
}

public sealed record RpcResponse([property: JsonRequired] Guid Id,
    [property: JsonRequired] bool Success, JsonElement? Result = null, string? Error = null)
{
    public static RpcResponse Ok<T>(Guid id, T result) => new(id, true, JsonSerializer.SerializeToElement(result, RpcMessages.Options));
    public static RpcResponse Reject(Guid id, string error) => new(id, false, Error: error);

    public T ReadResult<T>() => Success && Result is { } result
        ? result.Deserialize<T>(RpcMessages.Options) ?? throw new InvalidDataException("Null RPC result.")
        : throw new InvalidDataException(Error ?? "Missing RPC result.");
}

public sealed record HandshakeResult([property: JsonRequired] int Pid, [property: JsonRequired] int SessionId,
    [property: JsonRequired] string UserSid, [property: JsonRequired] string Version);
public sealed record HeartbeatResult([property: JsonRequired] DateTimeOffset TimestampUtc, [property: JsonRequired] int SessionId);
public sealed record LaunchAppResult([property: JsonRequired] int Pid);
public sealed record LaunchTargetResult(int? Pid, string TargetPath, bool UsedIsolatedProfile = false);
public sealed record ShutdownResult([property: JsonRequired] bool Accepted);

public sealed record WindowInfo([property: JsonRequired] long Hwnd, [property: JsonRequired] string Title,
    [property: JsonRequired] string ProcessName, [property: JsonRequired] int Pid,
    [property: JsonRequired] int Width, [property: JsonRequired] int Height, [property: JsonRequired] OwnerRole Owner);
public sealed record ListWindowsResult([property: JsonRequired] IReadOnlyList<WindowInfo> Windows,
    IReadOnlyList<long>? ProjectedHwnds = null);
public sealed record StartProjectionResult([property: JsonRequired] long Hwnd,
    [property: JsonRequired] string ChannelPath, [property: JsonRequired] int CapacityBytes);
public sealed record StopProjectionResult([property: JsonRequired] long Hwnd, [property: JsonRequired] bool Stopped);
public sealed record SetWindowOwnerResult([property: JsonRequired] long Hwnd, [property: JsonRequired] OwnerRole Owner,
    [property: JsonRequired] OwnerRole InputHolder);
public sealed record SetInputOwnerResult([property: JsonRequired] OwnerRole InputHolder);

// Each frame is a 32-bit little-endian byte length followed by UTF-8 JSON.
public static class RpcMessages
{
    public const int MaxPayloadBytes = 1024 * 1024;
    // Base64 screenshots can be much larger than requests; keep the request limit unchanged.
    public const int MaxPngBytes = 16 * 1024 * 1024;
    private static int PayloadLimit<T>() => typeof(T) == typeof(RpcResponse) ? MaxPngBytes * 2 : MaxPayloadBytes;
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter<RpcAction>(allowIntegerValues: false), new JsonStringEnumConverter<OwnerRole>(allowIntegerValues: false), new JsonStringEnumConverter<InputEventKind>(allowIntegerValues: false), new JsonStringEnumConverter<MouseButtonKind>(allowIntegerValues: false) }
    };

    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(message);
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, Options);
        if (payload.Length > PayloadLimit<T>())
            throw new InvalidDataException("RPC frame is too large.");
        var frame = new byte[sizeof(int) + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame, sizeof(int));
        await stream.WriteAsync(frame, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken cancellationToken = default)
        where T : class
    {
        var header = new byte[sizeof(int)];
        if (await stream.ReadAsync(header.AsMemory(0, 1), cancellationToken) == 0)
            return null;
        await stream.ReadExactlyAsync(header.AsMemory(1), cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > PayloadLimit<T>())
            throw new InvalidDataException("Invalid RPC frame length.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return JsonSerializer.Deserialize<T>(payload, Options) ?? throw new InvalidDataException("Null RPC frame.");
    }
}
