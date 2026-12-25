using MiroWorld.Core;
using MiroWorld.Host;

namespace MiroWorld.Tests;

public sealed class SerialInputDispatcherTests
{
    [Fact]
    public async Task CoalescesOnlyAdjacentMovesAndPreservesBarriers()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<int> sent = [];
        using var dispatcher = new SerialInputDispatcher(async (input, token) =>
        {
            sent.Add(input.X!.Value);
            await gate.Task.WaitAsync(token);
            if (input.Kind == InputEventKind.MouseUp) done.SetResult();
        });
        void Add(InputEventKind kind, int x) => dispatcher.Enqueue(new(kind, OwnerRole.Human, X: x, Y: 0));
        Add(InputEventKind.MouseMove, 1);
        Add(InputEventKind.MouseMove, 2);
        Add(InputEventKind.MouseMove, 3);
        Add(InputEventKind.MouseDown, 4);
        Add(InputEventKind.MouseMove, 5);
        Add(InputEventKind.MouseMove, 6);
        Add(InputEventKind.MouseUp, 7);
        Assert.Equal([1], sent);
        gate.SetResult();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([1, 3, 4, 6, 7], sent);
    }

    [Fact]
    public async Task DisposeCancelsAndClearsQueue()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var dispatcher = new SerialInputDispatcher(async (_, token) =>
        {
            calls++;
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cancelled.SetResult(); }
        });
        var input = new WindowInputEvent(InputEventKind.MouseDown, OwnerRole.Human);
        dispatcher.Enqueue(input);
        dispatcher.Enqueue(input);
        dispatcher.Dispose();
        dispatcher.Enqueue(input);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, calls);
    }
}
