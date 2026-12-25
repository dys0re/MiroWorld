namespace MiroWorld.Core;

public enum WorkspaceState
{
    Disconnected, Connecting, ConnectedReadOnly, ConnectedInteractive, Faulted
}

public sealed class WorkspaceStateMachine(string? agentPipeName = null)
{
    private bool hasConnected;

    // The endpoint belongs to the workspace, not an individual RDP transport connection.
    public string AgentPipeName { get; } = string.IsNullOrWhiteSpace(agentPipeName)
        ? $"MiroWorld-M1-{Guid.NewGuid():N}"
        : agentPipeName;
    public WorkspaceState State { get; private set; } = WorkspaceState.Disconnected;
    public int ReconnectCount { get; private set; }
    public bool IsConnected => State is WorkspaceState.ConnectedReadOnly or WorkspaceState.ConnectedInteractive;

    public void BeginConnect() => Move(WorkspaceState.Connecting, WorkspaceState.Disconnected, WorkspaceState.Faulted);

    public void ConfirmConnected()
    {
        Move(WorkspaceState.ConnectedReadOnly, WorkspaceState.Connecting);
        if (hasConnected)
            ReconnectCount++;
        hasConnected = true;
    }

    public void SetInteractive(bool interactive) => Move(
        interactive ? WorkspaceState.ConnectedInteractive : WorkspaceState.ConnectedReadOnly,
        WorkspaceState.ConnectedReadOnly, WorkspaceState.ConnectedInteractive);

    public void Disconnect() => Move(WorkspaceState.Disconnected, WorkspaceState.Connecting,
        WorkspaceState.ConnectedReadOnly, WorkspaceState.ConnectedInteractive, WorkspaceState.Faulted);

    public void Fail() => Move(WorkspaceState.Faulted, WorkspaceState.Connecting,
        WorkspaceState.ConnectedReadOnly, WorkspaceState.ConnectedInteractive);

    private void Move(WorkspaceState next, params WorkspaceState[] allowed)
    {
        if (!allowed.Contains(State))
            throw new InvalidOperationException($"Invalid workspace transition: {State} -> {next}.");
        State = next;
    }
}
