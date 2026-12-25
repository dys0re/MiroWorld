using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiroWorld.Core;

public enum RpcAction { Handshake, Heartbeat, LaunchApp, Shutdown, ListWindows, StartProjection, StopProjection, SetWindowOwner, SetInputOwner }

public sealed record RpcRequest([property: JsonRequired] Guid Id,
    [property: JsonRequired] RpcAction Action, string? AppKey = null, long? Hwnd = null, OwnerRole? Owner = null)
{
    public static RpcRequest Create(RpcAction action, string? appKey = null, long? hwnd = null, OwnerRole? owner = null) =>
        new(Guid.NewGuid(), action, appKey, hwnd, owner);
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
public sealed record ShutdownResult([property: JsonRequired] bool Accepted);

public sealed record WindowInfo([property: JsonRequired] long Hwnd, [property: JsonRequired] string Title,
    [property: JsonRequired] string ProcessName, [property: JsonRequired] int Pid,
    [property: JsonRequired] int Width, [property: JsonRequired] int Height, [property: JsonRequired] OwnerRole Owner);
public sealed record ListWindowsResult([property: JsonRequired] IReadOnlyList<WindowInfo> Windows);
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
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter<RpcAction>(allowIntegerValues: false), new JsonStringEnumConverter<OwnerRole>(allowIntegerValues: false) }
    };

    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(message);
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, Options);
        if (payload.Length > MaxPayloadBytes)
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
        if (length is <= 0 or > MaxPayloadBytes)
            throw new InvalidDataException("Invalid RPC frame length.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return JsonSerializer.Deserialize<T>(payload, Options) ?? throw new InvalidDataException("Null RPC frame.");
    }
}
