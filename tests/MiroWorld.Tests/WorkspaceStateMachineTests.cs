using MiroWorld.Core;

namespace MiroWorld.Tests;

public sealed class WorkspaceStateMachineTests
{
    [Fact]
    public void FirstConnectionDefaultsToReadOnlyAndCanTransferInput()
    {
        var state = new WorkspaceStateMachine();
        Assert.Equal(WorkspaceState.Disconnected, state.State);
        state.BeginConnect();
        Assert.Equal(WorkspaceState.Connecting, state.State);
        state.ConfirmConnected();
        Assert.Equal(WorkspaceState.ConnectedReadOnly, state.State);
        state.SetInteractive(true);
        Assert.Equal(WorkspaceState.ConnectedInteractive, state.State);
        state.SetInteractive(false);
        Assert.Equal(WorkspaceState.ConnectedReadOnly, state.State);
        Assert.Equal(0, state.ReconnectCount);
    }

    [Fact]
    public void ThreeSuccessfulReconnectsPreserveAgentPipeResetOwnershipAndIncreaseCount()
    {
        var state = new WorkspaceStateMachine();
        state.BeginConnect();
        state.ConfirmConnected();
        var originalPipe = state.AgentPipeName;
        for (var count = 1; count <= 3; count++)
        {
            state.SetInteractive(true);
            state.Disconnect();
            state.BeginConnect();
            state.ConfirmConnected();
            Assert.Equal(WorkspaceState.ConnectedReadOnly, state.State);
            Assert.Equal(count, state.ReconnectCount);
            Assert.Equal(originalPipe, state.AgentPipeName);
        }
    }

    [Fact]
    public void InvalidTransitionsAndFailedReconnectDoNotCount()
    {
        var state = new WorkspaceStateMachine();
        Assert.Throws<InvalidOperationException>(() => state.SetInteractive(true));
        Assert.Throws<InvalidOperationException>(state.ConfirmConnected);
        state.BeginConnect();
        Assert.Throws<InvalidOperationException>(state.BeginConnect);
        state.ConfirmConnected();
        state.Disconnect();
        state.BeginConnect();
        state.Fail();
        Assert.Equal(WorkspaceState.Faulted, state.State);
        Assert.Equal(0, state.ReconnectCount);
        Assert.Throws<InvalidOperationException>(state.ConfirmConnected);
        state.BeginConnect();
        state.ConfirmConnected();
        Assert.Equal(1, state.ReconnectCount);
    }
}
