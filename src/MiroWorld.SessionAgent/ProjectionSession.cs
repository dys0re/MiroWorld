using System.Diagnostics;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.SessionAgent;

internal sealed class ProjectionSession : IDisposable
{
    private readonly IFrameTransport channel;
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    public WindowInfo Window { get; }
    public StartProjectionResult Result { get; }

    public ProjectionSession(WindowInfo window, SharedMemoryFrameChannel transport, IWindowFrameCapture capture)
    {
        Window = window;
        channel = transport;
        Result = new StartProjectionResult(window.Hwnd, transport.ChannelPath, transport.CapacityBytes);
        worker = Task.Run(() => RunAsync(capture, stop.Token));
    }

    private async Task RunAsync(IWindowFrameCapture capture, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(67));
        var scratch = Array.Empty<byte>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (capture.TryCapture(Window, Result.CapacityBytes, ref scratch, out var info) &&
                    !token.IsCancellationRequested && info.TryGetByteCount(Result.CapacityBytes, out var length))
                    channel.TryWriteFrame(info, scratch.AsSpan(0, length));
                if (!await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                    break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Trace.TraceError("Projection {0} failed: {1}", Window.Hwnd, ex.Message); }
    }

    public void Dispose()
    {
        stop.Cancel();
        // PrintWindow is synchronous and can stall in the target. Retire the mapping immediately;
        // a late capture cannot publish, and the worker tears down GDI resources when Windows returns.
        channel.Dispose();
        _ = worker.ContinueWith(_ => stop.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
