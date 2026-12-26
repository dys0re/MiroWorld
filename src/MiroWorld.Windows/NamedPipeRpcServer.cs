using System.IO;
using System.Text.Json;
using MiroWorld.Core;

namespace MiroWorld.Windows;

public sealed class NamedPipeRpcServer(string pipeName, int parentSessionId, ISessionValidator sessionValidator)
{
    public async Task RunAsync(Func<RpcRequest, RpcResponse> dispatch, CancellationToken cancellationToken = default, Action? onDisconnect = null)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        using var pipe = ChildSessionPipeSecurity.CreateServer(pipeName);
        while (true)
        {
            await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            var shutdownPending = false;
            var authorized = false;
            try
            {
                if (!(authorized = sessionValidator.IsAllowed(pipe, parentSessionId)))
                    continue;

                while (true)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(TimeSpan.FromSeconds(10));
                    var request = await RpcMessages.ReadAsync<RpcRequest>(pipe, deadline.Token).ConfigureAwait(false);
                    if (request is null)
                        break;
                    var windowAction = request.Action is RpcAction.StartProjection or RpcAction.StopProjection or RpcAction.SetWindowOwner or RpcAction.SendWindowInput or RpcAction.ResizeWindow or RpcAction.CaptureWindowPng or RpcAction.GetWindowIcon;
                    var invalidLaunchTarget = request.Action == RpcAction.LaunchTarget
                        ? string.IsNullOrWhiteSpace(request.TargetPath) || request.TargetPath.Length > 4096 ||
                            request.TargetArguments is { Length: > 4096 } || request.WorkingDirectory is { Length: > 4096 }
                        : request.TargetPath is not null || request.TargetArguments is not null || request.WorkingDirectory is not null;
                    var response = invalidLaunchTarget || request.Id == Guid.Empty || (request.Action != RpcAction.LaunchApp && request.AppKey is not null) ||
                        (!windowAction && (request.Hwnd is not null || request.TargetPid is not null)) || request.TargetPid is <= 0 || (request.Action is not (RpcAction.SetWindowOwner or RpcAction.SetInputOwner) && request.Owner is not null) ||
                        (request.Action != RpcAction.SendWindowInput && request.Input is not null) ||
                        (request.Action != RpcAction.ResizeWindow && (request.Width is not null || request.Height is not null))
                        ? RpcResponse.Reject(request.Id, "Invalid request fields.")
                        : dispatch(request);
                    await RpcMessages.WriteAsync(pipe, response, deadline.Token).ConfigureAwait(false);
                    if (request.Action == RpcAction.Shutdown && response.Success)
                    {
                        shutdownPending = true;
                        // Keep the response available until the client closes, but never wait indefinitely.
                        try { await pipe.ReadAsync(new byte[1], deadline.Token).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { /* Idle or stalled client. */ }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
            {
                // Truncated or malformed frames are not recoverable on this connection.
            }
            finally
            {
                if (authorized)
                    onDisconnect?.Invoke();
                if (!shutdownPending)
                    pipe.Disconnect();
            }
        }
    }
}
