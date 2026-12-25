using MiroWorld.Core;

namespace MiroWorld.Host;

internal sealed class SerialInputDispatcher(Func<WindowInputEvent, CancellationToken, Task> send) : IDisposable
{
    private readonly LinkedList<WindowInputEvent> pending = new();
    private readonly CancellationTokenSource cancellation = new();
    private bool running, disposed;

    internal void Enqueue(WindowInputEvent input)
    {
        lock (pending)
        {
            if (disposed) return;
            if (input.Kind == InputEventKind.MouseMove && pending.Last is { Value.Kind: InputEventKind.MouseMove } last)
                last.Value = input;
            else
                pending.AddLast(input);
            if (running) return;
            running = true;
        }
        _ = DrainAsync();
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            WindowInputEvent input;
            CancellationToken token;
            lock (pending)
            {
                if (pending.First is not { } first)
                {
                    running = false;
                    return;
                }
                token = cancellation.Token;
                input = first.Value;
                pending.RemoveFirst();
            }
            if (token.IsCancellationRequested) return;
            try { await send(input, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
        }
    }

    public void Dispose()
    {
        lock (pending)
        {
            if (disposed) return;
            disposed = true;
            pending.Clear();
        }
        cancellation.Cancel();
        cancellation.Dispose();
    }
}
