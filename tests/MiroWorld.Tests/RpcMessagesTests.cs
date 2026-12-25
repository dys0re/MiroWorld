using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using MiroWorld.Core;

namespace MiroWorld.Tests;

public sealed class RpcMessagesTests
{
    [Fact]
    public async Task RoundTripsRequestAndTypedResponseAsSeparateFrames()
    {
        using var stream = new MemoryStream();
        var request = RpcRequest.Create(RpcAction.Handshake);
        var identity = new HandshakeResult(42, 2, "S-1-5-21-42", "1.0");
        await RpcMessages.WriteAsync(stream, request);
        await RpcMessages.WriteAsync(stream, RpcResponse.Ok(request.Id, identity));
        stream.Position = 0;
        Assert.Equal(request, await RpcMessages.ReadAsync<RpcRequest>(stream));
        var response = Assert.IsType<RpcResponse>(await RpcMessages.ReadAsync<RpcResponse>(stream));
        Assert.Equal(request.Id, response.Id);
        Assert.Equal(identity, response.ReadResult<HandshakeResult>());
        Assert.Null(await RpcMessages.ReadAsync<RpcRequest>(stream));
    }

    [Fact]
    public void RejectedResponseCannotBeReadAsResult() => Assert.Throws<InvalidDataException>(() =>
        RpcResponse.Reject(Guid.NewGuid(), "not allowed").ReadResult<LaunchAppResult>());

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(RpcMessages.MaxPayloadBytes + 1)]
    public async Task RefusesInvalidFrameLength(int size)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, size);
        using var stream = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => RpcMessages.ReadAsync<RpcRequest>(stream));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"id\":\"12345678-1234-1234-1234-123456789012\",\"action\":73}")]
    [InlineData("{\"id\":\"12345678-1234-1234-1234-123456789012\",\"action\":\"Execute\"}")]
    [InlineData("{\"id\":\"12345678-1234-1234-1234-123456789012\",\"action\":\"LaunchApp\",\"args\":[]}")]
    public async Task RefusesMalformedOrUnknownMessages(string payload)
    {
        using var stream = Frame(payload);
        await Assert.ThrowsAsync<JsonException>(() => RpcMessages.ReadAsync<RpcRequest>(stream));
    }

    [Fact]
    public async Task TruncatedPayloadIsNotCleanEndOfStream()
    {
        using var stream = Frame("{}", declaredLength: 5);
        await Assert.ThrowsAsync<EndOfStreamException>(() => RpcMessages.ReadAsync<RpcRequest>(stream));
    }

    [Fact]
    public async Task OversizedWriteIsRejectedBeforeSendingBytes()
    {
        using var stream = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => RpcMessages.WriteAsync(stream,
            RpcRequest.Create(RpcAction.LaunchApp, new string('x', RpcMessages.MaxPayloadBytes))));
        Assert.Equal(0L, stream.Length);
    }

    private static MemoryStream Frame(string json, int? declaredLength = null)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, declaredLength ?? payload.Length);
        payload.CopyTo(frame, 4);
        return new MemoryStream(frame);
    }
}
