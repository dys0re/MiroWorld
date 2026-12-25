using System.IO;
using MiroWorld.Core;

namespace MiroWorld.Windows;

public sealed class NamedPipeRpcClient(string pipeName, int expectedChildSession, int? expectedServerPid = null)
{
    public async Task<(RpcResponse Response, uint ServerPid)> SendAsync(RpcRequest request, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var pipe = ChildSessionPipeSecurity.CreateClient(pipeName);
        await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
        var server = ChildSessionPipeSecurity.GetServerIdentity(pipe);
        if (server.SessionId != expectedChildSession)
            throw new UnauthorizedAccessException($"Pipe server session {server.SessionId} is not the expected session {expectedChildSession}.");

        if (expectedServerPid is { } pid && server.ProcessId != pid)
            throw new UnauthorizedAccessException("The agent process changed; perform a new handshake.");

        await RpcMessages.WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
        var response = await RpcMessages.ReadAsync<RpcResponse>(pipe, deadline.Token).ConfigureAwait(false)
            ?? throw new EndOfStreamException("RPC server closed without replying.");
        if (response.Id != request.Id || (response.Success
                ? response.Result is null || response.Error is not null
                : string.IsNullOrWhiteSpace(response.Error) || response.Result is not null))
            throw new InvalidDataException("Invalid RPC response envelope.");
        return (response, server.ProcessId);
    }
}
