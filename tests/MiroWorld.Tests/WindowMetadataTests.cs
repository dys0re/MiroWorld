using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using MiroWorld.Core;

namespace MiroWorld.Tests;

public sealed class WindowMetadataTests
{
    private const long Hwnd = 0x1_0000_0100;

    [Fact]
    public async Task WindowInfoRoundTripsWithProcessDimensionsAndOwnership()
    {
        var window = new WindowInfo(Hwnd, "编辑器 📝", "notepad", 123, 1920, 1080, OwnerRole.Human);
        Assert.Equal(window, await RoundTrip(window));
    }

    [Theory]
    [InlineData(RpcAction.ListWindows)]
    [InlineData(RpcAction.StartProjection, Hwnd)]
    [InlineData(RpcAction.StopProjection, Hwnd)]
    [InlineData(RpcAction.SetWindowOwner, Hwnd, OwnerRole.Human)]
    public async Task RequestsRoundTrip(RpcAction action, long? hwnd = null, OwnerRole? owner = null)
    {
        var request = RpcRequest.Create(action, hwnd: hwnd, owner: owner);
        Assert.Equal(request, await RoundTrip(request));
    }

    [Fact]
    public async Task ResultsRoundTripInsideResponseEnvelope()
    {
        var window = new WindowInfo(Hwnd, "Notepad", "notepad", 123, 900, 600, OwnerRole.Agent);
        Assert.Equal(window, Assert.Single((await RoundTrip(RpcResponse.Ok(Guid.NewGuid(), new ListWindowsResult([window]))))
            .ReadResult<ListWindowsResult>().Windows));
        await VerifyResult(new StartProjectionResult(Hwnd, @"C:\Frames\test.shm", 900 * 600 * 4));
        await VerifyResult(new StopProjectionResult(Hwnd, true));
        await VerifyResult(new SetWindowOwnerResult(Hwnd, OwnerRole.Agent, OwnerRole.Human));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("\"Other\"")]
    public async Task UnknownOrNumericOwnerIsRejected(string value)
    {
        var json = $$"""{"id":"{{Guid.NewGuid()}}","action":"SetWindowOwner","hwnd":120,"owner":{{value}}}""";
        var payload = Encoding.UTF8.GetBytes(json);
        var bytes = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, payload.Length);
        payload.CopyTo(bytes, 4);
        using var stream = new MemoryStream(bytes);
        await Assert.ThrowsAsync<JsonException>(() => RpcMessages.ReadAsync<RpcRequest>(stream));
    }

    private static async Task VerifyResult<T>(T value) => Assert.Equal(value,
        (await RoundTrip(RpcResponse.Ok(Guid.NewGuid(), value))).ReadResult<T>());

    private static async Task<T> RoundTrip<T>(T item) where T : class
    {
        using var stream = new MemoryStream();
        await RpcMessages.WriteAsync(stream, item);
        stream.Position = 0;
        return Assert.IsType<T>(await RpcMessages.ReadAsync<T>(stream));
    }
}
