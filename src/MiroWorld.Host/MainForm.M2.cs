using System.IO;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.Host;

internal sealed partial class MainForm
{
    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(6);
    private readonly System.Windows.Forms.Timer keepAlive = new() { Interval = 2500 };
    private readonly Button taskViewButton = new() { Text = "Task View (Ctrl+Alt+Space)", AutoSize = true };
    private readonly Dictionary<long, ProjectedWindowForm> projections = new();
    private readonly WindowEnumerator windowEnumerator = new();
    private NamedPipeRpcConnection? agentConnection;
    private AgentTaskViewForm? taskView;
    private GlobalHotkeyManager? hotkey;
    private bool heartbeatInFlight;
    private bool m2Busy;

    private void ResetAgentConnection()
    {
        keepAlive.Stop();
        var rpc = agentConnection;
        agentConnection = null;
        agent = null;
        rpc?.Dispose();
        foreach (var form in projections.Values.ToArray())
            form.Close();
        projections.Clear();
        taskView?.Close();
    }

    private async Task<RpcResponse> SendAgentAsync(NamedPipeRpcConnection rpc, RpcRequest request)
    {
        if (agentConnection != rpc || connection is null)
            throw new OperationCanceledException();
        var token = connection.Token;
        try
        {
            if (RequireChildSession() != agent!.SessionId)
                throw new UnauthorizedAccessException("Child session changed; perform a new handshake.");
            var result = await rpc.SendAsync(request, RpcTimeout, token);
            token.ThrowIfCancellationRequested();
            if (agentConnection != rpc)
                throw new OperationCanceledException();
            return result;
        }
        catch
        {
            if (agentConnection == rpc)
            {
                ResetAgentConnection();
                UpdateUi();
            }
            throw;
        }
    }

    private HeartbeatResult VerifyHeartbeat(RpcResponse response)
    {
        var beat = response.ReadResult<HeartbeatResult>();
        if (beat.SessionId != agent?.SessionId)
            throw new InvalidDataException("Heartbeat session mismatch.");
        return beat;
    }

    private async Task KeepAgentAliveAsync()
    {
        if (heartbeatInFlight || agentConnection is not { } rpc)
            return;
        heartbeatInFlight = true;
        try { VerifyHeartbeat(await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.Heartbeat))); }
        catch (Exception ex) when (IsOperational(ex) || ex is OperationCanceledException)
        {
            if (agentConnection == rpc)
            {
                ResetAgentConnection();
                UpdateUi();
            }
            if (ex is not OperationCanceledException)
                Log($"Agent connection lost: {ex.Message}");
        }
        finally { heartbeatInFlight = false; }
    }

    private void ToggleTaskView()
    {
        if (taskView is { } current)
        {
            current.Close();
            return;
        }
        var form = new AgentTaskViewForm(Screen.FromControl(this).WorkingArea);
        taskView = form;
        form.FormClosed += (_, _) => { if (taskView == form) taskView = null; };
        form.RefreshWindows += async () => await RefreshTaskViewAsync(form);
        form.Project += async window => await RunProjectionActionAsync(() => OpenProjectionAsync(window));
        form.ToggleOwner += async window => await RunProjectionActionAsync(() => ToggleOwnerAsync(window.Hwnd, window.Owner));
        form.Observe += async () => await RunUiAsync(() => ObserveHostAsync(form));
        form.Show(this);
        _ = RefreshTaskViewAsync(form);
    }

    private async Task RefreshTaskViewAsync(AgentTaskViewForm form)
    {
        try
        {
            var desktop = windowEnumerator.ListWindows(skipCurrentProcess: true);
            if (agentConnection is not { } rpc)
            {
                form.SetWindows(desktop, [], "请连接子会话并完成 Agent 握手。");
                return;
            }
            var response = await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.ListWindows));
            if (taskView == form && !form.IsDisposed)
            {
                var windows = response.ReadResult<ListWindowsResult>().Windows;
                foreach (var window in windows)
                    if (projections.TryGetValue(window.Hwnd, out var projected))
                        projected.SetOwnerRole(window.Owner);
                form.SetWindows(desktop, windows, "投射窗仅供观察；接管与归还仅更改租约。");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsOperational(ex)) { Log($"Task View: {ex.Message}"); }
    }

    private async Task RunProjectionActionAsync(Func<Task> action)
    {
        if (m2Busy)
            return;
        m2Busy = true;
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsOperational(ex) || ex is ArgumentException) { Log($"Projection: {ex.Message}"); }
        finally { m2Busy = false; }
    }

    private async Task OpenProjectionAsync(WindowInfo window)
    {
        if (projections.TryGetValue(window.Hwnd, out var existing))
        {
            if (existing.WindowState == FormWindowState.Minimized)
                existing.WindowState = FormWindowState.Normal;
            existing.Activate();
            return;
        }
        var rpc = agentConnection ?? throw new InvalidOperationException("Handshake first.");
        var response = await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.StartProjection, hwnd: window.Hwnd));
        var projection = response.ReadResult<StartProjectionResult>();
        if (projection.Hwnd != window.Hwnd)
            throw new InvalidDataException("Projection HWND mismatch.");
        IFrameTransport? channel = null;
        ProjectedWindowForm? form = null;
        try
        {
            channel = SharedMemoryFrameChannel.OpenReader(projection.ChannelPath, projection.CapacityBytes);
            form = new ProjectedWindowForm(window, channel);
            channel = null;
            form.ToggleOwner += async () => await RunProjectionActionAsync(() => ToggleOwnerAsync(window.Hwnd, form.OwnerRole));
            projections.Add(window.Hwnd, form);
            form.Show(); // No owner: a normal independent taskbar and Alt+Tab window.
            form.FormClosed += async (_, _) =>
            {
                projections.Remove(window.Hwnd);
                await StopProjectionAsync(rpc, window.Hwnd);
            };
        }
        catch
        {
            projections.Remove(window.Hwnd);
            form?.Dispose();
            channel?.Dispose();
            await StopProjectionAsync(rpc, window.Hwnd);
            throw;
        }
    }

    private async Task StopProjectionAsync(NamedPipeRpcConnection rpc, long hwnd)
    {
        if (agentConnection != rpc)
            return;
        try { (await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.StopProjection, hwnd: hwnd))).ReadResult<StopProjectionResult>(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsOperational(ex)) { Log($"Stop projection: {ex.Message}"); }
    }

    private async Task ToggleOwnerAsync(long hwnd, OwnerRole owner)
    {
        var rpc = agentConnection ?? throw new InvalidOperationException("Handshake first.");
        var next = owner == OwnerRole.Human ? OwnerRole.Agent : OwnerRole.Human;
        var response = await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.SetWindowOwner, hwnd: hwnd, owner: next));
        var assigned = response.ReadResult<SetWindowOwnerResult>();
        if (assigned.Hwnd != hwnd)
            throw new InvalidDataException("Owner response HWND mismatch.");
        if (projections.TryGetValue(hwnd, out var form))
            form.SetOwnerRole(assigned.Owner);
        taskView?.UpdateOwner(assigned);
    }

    private async Task SyncInputOwnerAsync(OwnerRole owner)
    {
        if (agentConnection is not { } rpc)
            return;
        var response = await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.SetInputOwner, owner: owner));
        var result = response.ReadResult<SetInputOwnerResult>();
        if (result.InputHolder != owner)
            throw new InvalidOperationException($"Input lease transition to {owner} was not granted (holder: {result.InputHolder}).");
    }

    private async Task SetInteractiveModeAsync(bool interactive)
    {
        if (!workspace.IsConnected || view is null)
            return;
        if (interactive)
        {
            if (agentConnection is not null)
                await SyncInputOwnerAsync(OwnerRole.Human);
            view.SetInteractive(true);
            workspace.SetInteractive(true);
            view.Focus();
            UpdateUi();
            return;
        }
        if (!view.SetInteractive(false))
        {
            Log("Failed to switch to Read-Only mode: native RDP focus did not leave the ActiveX subtree.");
            UpdateUi();
            return;
        }
        workspace.SetInteractive(false);
        UpdateUi();
        if (agentConnection is not null)
        {
            try { await SyncInputOwnerAsync(OwnerRole.Agent); }
            catch (Exception ex) when (IsOperational(ex) || ex is OperationCanceledException)
            {
                Log($"Failed to release agent input lease: {ex.Message}");
            }
        }
    }

    private async Task ObserveHostAsync(AgentTaskViewForm form)
    {
        form.Close();
        if (workspace.State == WorkspaceState.ConnectedInteractive && view is not null)
            await SetInteractiveModeAsync(false);
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
        UpdateUi();
    }

    private async Task ResetChildSessionAsync()
    {
        RefreshWts();
        if (childSession is not { } targetSession || targetSession <= 0 || targetSession == parentSession)
        {
            Log("No active child session to reset.");
            return;
        }
        Log($"Logging off child session {targetSession} so next Connect triggers a clean logon and auto-starts SessionAgent...");
        if (workspace.IsConnected || workspace.State == WorkspaceState.Connecting)
        {
            try { view?.Disconnect(); }
            catch (Exception ex) when (IsOperational(ex)) { }
            ResetConnection();
            workspace.Disconnect();
        }
        await Task.Run(() => wts.LogoffChildSession(targetSession));
        RefreshWts();
        Log($"Child session {targetSession} logged off. Click Connect to start a fresh session with auto-launched Agent.");
    }
}
