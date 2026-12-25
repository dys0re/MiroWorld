using System.IO;
using System.IO.Pipes;
using MiroWorld.Core;

namespace MiroWorld.Windows;

public sealed class NamedPipeRpcClient(string pipeName, int expectedChildSession, int? expectedServerPid = null)
{
    public async Task<NamedPipeRpcConnection> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var pipe = ChildSessionPipeSecurity.CreateClient(pipeName);
        try
        {
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            var server = ChildSessionPipeSecurity.GetServerIdentity(pipe);
            if (server.SessionId != expectedChildSession)
                throw new UnauthorizedAccessException($"Pipe server session {server.SessionId} is not the expected session {expectedChildSession}.");
            if (expectedServerPid is { } pid && server.ProcessId != pid)
                throw new UnauthorizedAccessException("The agent process changed; perform a new handshake.");
            return new NamedPipeRpcConnection(pipe, server.ProcessId);
        }
        catch { pipe.Dispose(); throw; }
    }

    public async Task<(RpcResponse Response, uint ServerPid)> SendAsync(RpcRequest request, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var connection = await ConnectAsync(timeout, deadline.Token).ConfigureAwait(false);
        return (await connection.SendAsync(request, timeout, deadline.Token).ConfigureAwait(false), connection.ServerPid);
    }
}

public sealed class NamedPipeRpcConnection : IDisposable
{
    private readonly NamedPipeClientStream pipe;
    private readonly SemaphoreSlim exchange = new(1, 1);
    public uint ServerPid { get; }

    internal NamedPipeRpcConnection(NamedPipeClientStream pipe, uint serverPid) => (this.pipe, ServerPid) = (pipe, serverPid);

    public async Task<RpcResponse> SendAsync(RpcRequest request, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var deadline = new CancellationTokenSource(timeout);
        using var queued = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try { await exchange.WaitAsync(queued.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            deadline.Token.ThrowIfCancellationRequested();
            // Once the frame starts, caller cancellation must not interrupt the exchange.
            try
            {
                await RpcMessages.WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
                var response = await RpcMessages.ReadAsync<RpcResponse>(pipe, deadline.Token).ConfigureAwait(false)
                    ?? throw new EndOfStreamException("RPC server closed without replying.");
                if (response.Id != request.Id || (response.Success
                        ? response.Result is null || response.Error is not null
                        : string.IsNullOrWhiteSpace(response.Error) || response.Result is not null))
                    throw new InvalidDataException("Invalid RPC response envelope.");
                return response;
            }
            catch { Dispose(); throw; } // Must not reuse a connection after a partial exchange.
        }
        finally { exchange.Release(); }
    }

    public void Dispose() => pipe.Dispose();
}
