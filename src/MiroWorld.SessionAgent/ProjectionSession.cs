using System.Diagnostics;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.SessionAgent;

internal sealed class ProjectionSession : IDisposable
{
    private readonly IFrameTransport channel;
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public WindowInfo Window { get; }
    public StartProjectionResult Result { get; }

    public ProjectionSession(WindowInfo window, SharedMemoryFrameChannel transport, IWindowFrameCapture? capture)
    {
        Window = window;
        channel = transport;
        Result = new StartProjectionResult(window.Hwnd, transport.ChannelPath, transport.CapacityBytes);
        var worker = new Thread(() => Run(capture)) { IsBackground = true };
        worker.Start();
    }

    internal static int CaptureInterval(FrameWriteResult result, ref int unchanged)
    {
        unchanged = result == FrameWriteResult.Unchanged ? Math.Min(unchanged + 1, 10) : 0;
        return unchanged >= 10 ? 67 : 16;
    }

    private void Run(IWindowFrameCapture? injected)
    {
        using var owned = injected is null ? new PrintWindowFrameCapture() : null;
        var capture = injected ?? owned!;
        var token = stop.Token;
        var unchanged = 0;
        FrameWriteResult result = default;
        bool Publish(FrameInfo info, ReadOnlySpan<byte> pixels)
        {
            if (token.IsCancellationRequested) return false;
            result = channel.TryWriteChangedFrame(info, pixels);
            return result != FrameWriteResult.Failed;
        }
        FrameConsumer consume = Publish;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var start = Stopwatch.GetTimestamp();
                result = FrameWriteResult.Failed;
                if (capture is IProjectionFrameCapture projection && channel is SharedMemoryFrameChannel shm)
                    result = projection.TryCaptureProjection(Window, Result.CapacityBytes, shm.TryWriteProjectionFrame);
                else
                    capture.TryCapture(Window, Result.CapacityBytes, consume);
                var interval = CaptureInterval(result, ref unchanged);
                var delay = Math.Max(0, interval - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                if (token.WaitHandle.WaitOne(delay)) break;
            }
        }
        catch (Exception ex) { Trace.TraceError("Projection {0} failed: {1}", Window.Hwnd, ex.Message); }
        finally { finished.SetResult(); }
    }

    public void Dispose()
    {
        stop.Cancel();
        // PrintWindow is synchronous and can stall in the target. Retire the mapping immediately;
        // a late capture cannot publish, and the worker tears down GDI resources when Windows returns.
        channel.Dispose();
        _ = finished.Task.ContinueWith(_ => stop.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
