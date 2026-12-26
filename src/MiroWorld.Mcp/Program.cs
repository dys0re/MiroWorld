using System.ComponentModel;
using System.Text;
using System.Text.Json;
using MiroWorld.Core;
using MiroWorld.Mcp;
using MiroWorld.Windows;

var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
using var input = new StreamReader(Console.OpenStandardInput(), utf8);
using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { NewLine = "\n" };
var server = new McpStdioServer(input, output, DispatchAsync);
await server.RunAsync();

static async Task<McpBridgeResponse> DispatchAsync(McpBridgeRequest request, CancellationToken ct)
{
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
    deadline.CancelAfter(TimeSpan.FromSeconds(20));
    var token = deadline.Token;
    try
    {
        var session = WtsChildSessionService.CurrentSessionId;
        using var pipe = ChildSessionPipeSecurity.CreateClient(McpBridgeProtocol.PipeNameForSession(session));
        await pipe.ConnectAsync(token).ConfigureAwait(false);
        if (ChildSessionPipeSecurity.GetServerIdentity(pipe).SessionId != session)
            throw new UnauthorizedAccessException("The Host pipe belongs to a different Windows session.");
        await RpcMessages.WriteAsync(pipe, request, token).ConfigureAwait(false);
        return await RpcMessages.ReadAsync<McpBridgeResponse>(pipe, token).ConfigureAwait(false)
            ?? throw new EndOfStreamException("The Host closed the pipe without a response.");
    }
    catch (Exception ex) when (ex is IOException or TimeoutException || ex is OperationCanceledException && !ct.IsCancellationRequested)
    {
        Console.Error.WriteLine($"MiroWorld MCP bridge error: {ex.GetType().Name}: {ex.Message}");
        return new(McpBridgeProtocol.Version, request.Id, false, "HOST_NOT_RUNNING",
            "The MiroWorld Host is unavailable or did not reply in time. Check the tray and window state before retrying.", true);
    }
    catch (Exception ex) when (ex is InvalidDataException or JsonException or UnauthorizedAccessException or Win32Exception)
    {
        Console.Error.WriteLine($"MiroWorld MCP rejected the Host bridge connection or response: {ex.Message}");
        return new(McpBridgeProtocol.Version, request.Id, false, "BRIDGE_ERROR", "The Host bridge could not be verified.");
    }
}
