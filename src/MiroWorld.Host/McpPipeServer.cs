using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.Host;

internal sealed class McpPipeServer : IDisposable
{
    private readonly NamedPipeServerStream pipe;
    private readonly CancellationTokenSource shutdown = new();
    private int disposed;
    private volatile bool enabled = true;
    internal bool Enabled { get => enabled; set => enabled = value; }
    internal Task Completion { get; }

    internal McpPipeServer(int hostSessionId, CuaCommandService service, string? pipeNameOverride = null)
    {
        pipe = ChildSessionPipeSecurity.CreateServer(pipeNameOverride ?? McpBridgeProtocol.PipeNameForSession(hostSessionId));
        var stop = shutdown.Token;
        Completion = Task.Run(() => RunAsync(hostSessionId, service, stop));
    }

    private async Task RunAsync(int hostSessionId, CuaCommandService service, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                try
                {
                    if (!ChildSessionPipeSecurity.TryGetClientSessionId(pipe, out var session) || session != hostSessionId)
                        continue;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    deadline.CancelAfter(TimeSpan.FromSeconds(20));
                    var token = deadline.Token;
                    McpBridgeRequest? request;
                    using (var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        readDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                        request = await RpcMessages.ReadAsync<McpBridgeRequest>(pipe, readDeadline.Token).ConfigureAwait(false);
                    }
                    if (request is null) continue;
                    var response = Enabled
                        ? await service.HandleAsync(request, token).ConfigureAwait(false)
                        : CuaCommandService.Error(request, "MCP_DISABLED", "Enable MCP access in the MiroWorld tray menu.");
                    await RpcMessages.WriteAsync(pipe, response, token).ConfigureAwait(false);
                    // Disconnect discards unread bytes. Give the client time to read and close.
                    using var drainDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    drainDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                    var eof = new byte[1];
                    while (await pipe.ReadAsync(eof, drainDeadline.Token).ConfigureAwait(false) > 0) { }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException)
                {
                    // A broken, malformed or timed-out connection must not stop the listener.
                    Trace.TraceWarning("MCP bridge connection ended: {0}", ex.Message);
                }
                finally
                {
                    if (!stop.IsCancellationRequested) pipe.Disconnect();
                }
            }
        }
        catch (Exception ex) when (stop.IsCancellationRequested && ex is (OperationCanceledException or ObjectDisposedException or IOException)) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Trace.TraceError("MCP bridge listener stopped: {0}", ex.Message);
        }
        finally { pipe.Dispose(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        shutdown.Cancel();
        pipe.Dispose();
        shutdown.Dispose();
    }
}
