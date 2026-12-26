using System.Diagnostics;
using System.IO;
using System.Text.Json;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.Host;

internal sealed partial class MainForm
{
    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(6);
    private readonly System.Windows.Forms.Timer keepAlive = new() { Interval = 2500 };
    private readonly MaterialButton taskViewButton = new() { Variant = MaterialButtonVariant.FilledTonal, Text = "任务视图" };
    private readonly Dictionary<long, ProjectedWindowForm> projections = new();
    private readonly WindowEnumerator windowEnumerator = new();
    private NamedPipeRpcConnection? agentConnection;
    private AgentTaskViewForm? taskView;
    private GlobalHotkeyManager? hotkey;
    private bool heartbeatInFlight;
    private bool m2Busy;
    private long? lastInputRejection;
    private long? lastResizeRejection;
    private readonly MaterialButton hideToTray = new() { Text = "收起至托盘" };
    private readonly MaterialButton copyCuaToken = new() { Text = "Copy CUA Token", Enabled = false };
    private readonly MaterialButton copyMcpConfig = new() { Text = "复制 MCP 配置" };
    private NotifyIcon? trayIcon;
    private ContextMenuStrip? trayMenu;
    private Rectangle? consoleBounds;
    private bool consoleWasMaximized;
    private CuaHttpServer? cua;
    private CuaCommandService? cuaCommands;
    private McpPipeServer? mcpPipe;
    private static string McpExePath => Path.Combine(AppContext.BaseDirectory, "MiroWorld.Mcp.exe");

    private void StartUnityServices()
    {
        trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Show Console", null, (_, _) => ShowConsole());
        trayMenu.Items.Add("Task View (Ctrl+Alt+Space)", null, (_, _) => ToggleTaskView());
        contextMenuItem = new ToolStripMenuItem();
        contextMenuItem.Click += (_, _) => ToggleExplorerContextMenu();
        trayMenu.Items.Add(contextMenuItem);
        checkUpdatesMenuItem.Click += async (_, _) => await CheckForUpdatesAsync(manual: true);
        trayMenu.Items.Add(checkUpdatesMenuItem);
        trayMenu.Opening += (_, _) => UpdateExplorerContextMenuLabel();
        UpdateExplorerContextMenuLabel();
        contextMenuButton.Click += (_, _) => ToggleExplorerContextMenu();
        StartMcp(trayMenu);
        copyMcpConfig.Click += async (_, _) => await RunUiAsync(() =>
        {
            Clipboard.SetText(GetMcpJsonConfig());
            Log("已复制 MCP 配置。");
            return Task.CompletedTask;
        });
        trayMenu.Items.Add("Exit", null, (_, _) => Close());
        trayIcon = new NotifyIcon { Icon = applicationIcon ?? SystemIcons.Application, Text = "MiroWorld Unity", ContextMenuStrip = trayMenu, Visible = true };
        trayIcon.DoubleClick += (_, _) => ShowConsole();
        hideToTray.Click += (_, _) => HideConsoleToTray();
        copyCuaToken.Click += async (_, _) => await RunUiAsync(() =>
        {
            if (cua is { } server)
                Clipboard.SetText(server.Token);
            return Task.CompletedTask;
        });
        StartCua();
        UpdateUi();
    }

    private void StartMcp(ContextMenuStrip menu)
    {
        var commands = new CuaCommandService((generation, request, token) => InvokeAsync(async ct =>
        {
            ct.ThrowIfCancellationRequested();
            if (updating)
                return RpcResponse.Reject(request.Id, "HOST_UPDATING: MiroWorld is preparing an update.");
            if (mcpPipe?.Enabled != true)
                return RpcResponse.Reject(request.Id, "MCP_DISABLED: Enable MCP access in the MiroWorld tray menu.");
            if (agentConnection is not { } rpc || !cuaCommands!.IsCurrentGeneration(generation))
                return RpcResponse.Reject(request.Id, "SESSION_NOT_READY: Connect to the child session first.");
            return await SendAgentAsync(rpc, request, ct);
        }, token));
        cuaCommands = commands;
        try { mcpPipe = new McpPipeServer(parentSession, commands); }
        catch (Exception ex) when (IsOperational(ex)) { Log($"MCP listener could not start: {ex.Message}"); }

        var agentMenu = new ToolStripMenuItem("AI Agent 接入");
        var toggle = new ToolStripMenuItem("启用 MCP 接入")
        {
            CheckOnClick = true, Checked = mcpPipe?.Enabled == true, Enabled = mcpPipe is not null
        };
        toggle.CheckedChanged += (_, _) =>
        {
            if (mcpPipe is { } server) server.Enabled = toggle.Checked;
            if (!toggle.Checked) commands.InvalidateAll();
        };
        agentMenu.DropDownItems.Add(toggle);
        AddCopy("复制 Codex 配置（TOML）", () => $"[mcp_servers.miroworld]\ncommand = '{McpExePath}'\nargs = []");
        AddCopy("复制 Codex CLI 命令", () => $"codex mcp add miroworld -- \"{McpExePath}\"");
        AddCopy("复制 MCP JSON 配置（Claude / Cursor / DeepSeek）", GetMcpJsonConfig);
        menu.Items.Add(agentMenu);

        void AddCopy(string label, Func<string> text) => agentMenu.DropDownItems.Add(label, null, async (_, _) =>
            await RunUiAsync(() => { Clipboard.SetText(text()); return Task.CompletedTask; }));
    }

    private static string GetMcpJsonConfig() => JsonSerializer.Serialize(new
    {
        mcpServers = new { miroworld = new { command = McpExePath, args = Array.Empty<string>() } }
    });

    private void StartCua()
    {
        try
        {
            cua = new CuaHttpServer((request, token) => InvokeAsync(async ct =>
            {
                ct.ThrowIfCancellationRequested();
                if (updating)
                    throw new InvalidOperationException("MiroWorld is preparing an update.");
                var rpc = agentConnection ?? throw new InvalidOperationException("Handshake first.");
                return await SendAgentAsync(rpc, request);
            }, token));
            copyCuaToken.Enabled = true;
        }
        catch (Exception ex) when (IsOperational(ex)) { Log($"CUA listener could not start: {ex.Message}"); }
    }

    private void HideConsoleToTray()
    {
        if (consoleBounds is not null || trayIcon is null)
            return;
        consoleWasMaximized = WindowState == FormWindowState.Maximized;
        consoleBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        if (WindowState != FormWindowState.Normal)
            WindowState = FormWindowState.Normal;
        ShowInTaskbar = false;
        Bounds = new Rectangle(new Point(-32000, -32000), consoleBounds.Value.Size);
    }

    internal void ShowConsole()
    {
        if (consoleBounds is { } saved)
        {
            consoleBounds = null;
            ShowInTaskbar = true;
            Bounds = saved;
            if (consoleWasMaximized)
                WindowState = FormWindowState.Maximized;
        }
        else if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
    }

    private void StopUnityServices()
    {
        mcpPipe?.Dispose();
        cuaCommands?.InvalidateAll();
        cua?.Dispose();
        trayIcon?.Dispose();
        trayMenu?.Dispose();
    }

    private void ResetAgentConnection()
    {
        cuaCommands?.InvalidateAll();
        keepAlive.Stop();
        var rpc = agentConnection;
        agentConnection = null;
        agent = null;
        rpc?.Dispose();
        CloseWorkspaceWindows();
    }

    private void CloseWorkspaceWindows()
    {
        foreach (var form in projections.Values.ToArray())
            form.Close();
        projections.Clear();
        taskView?.Close();
    }

    private async Task<RpcResponse> SendAgentAsync(NamedPipeRpcConnection rpc, RpcRequest request, CancellationToken cancellationToken = default)
    {
        if (updating || agentConnection != rpc || connection is null)
            throw new OperationCanceledException();
        var token = connection.Token;
        using var queued = CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken);
        try
        {
            if (RequireChildSession() != agent!.SessionId)
                throw new UnauthorizedAccessException("Child session changed; perform a new handshake.");
            var result = await rpc.SendAsync(request, RpcTimeout, queued.Token);
            token.ThrowIfCancellationRequested();
            if (updating || agentConnection != rpc)
                throw new OperationCanceledException();
            return result;
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested &&
            !token.IsCancellationRequested && ex.CancellationToken == queued.Token)
        {
            throw; // The projection closed before the request started; the pipe is still usable.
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
        try
        {
            VerifyHeartbeat(await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.Heartbeat)));
            if (projections.Count > 0)
            {
                var snapshot = projections.ToArray();
                var response = await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.ListWindows));
                SyncProjectionMetadata(response.ReadResult<ListWindowsResult>(), snapshot, syncOwner: false);
            }
        }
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
        OpenTaskView();
    }

    private void OpenTaskView()
    {
        if (updating)
            return;
        if (taskView is { } existing)
        {
            existing.Activate();
            return;
        }

        var screen = consoleBounds is { } saved ? Screen.FromRectangle(saved) : Screen.FromControl(this);
        var form = new AgentTaskViewForm(screen.WorkingArea);
        taskView = form;
        form.FormClosed += (_, _) => { if (taskView == form) taskView = null; };
        form.RefreshWindows += async () => await RefreshTaskViewAsync(form);
        form.Project += async window => await RunProjectionActionAsync(() => OpenProjectionAsync(window, form));
        form.ToggleOwner += async window => await RunProjectionActionAsync(() => ToggleOwnerAsync(window.Hwnd, window.Owner, window.Pid));
        form.Observe += async () => await RunUiAsync(() => ObserveHostAsync(form));
        form.Show();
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
            var snapshot = projections.ToArray();
            var response = await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.ListWindows));
            if (taskView == form && !form.IsDisposed)
            {
                var listed = response.ReadResult<ListWindowsResult>();
                SyncProjectionMetadata(listed, snapshot, syncOwner: true);
                form.SetWindows(desktop, listed.Windows, "投射窗仅供观察；接管与归还仅更改租约。");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsOperational(ex)) { Log($"Task View: {ex.Message}"); }
    }

    private void SyncProjectionMetadata(ListWindowsResult listed, KeyValuePair<long, ProjectedWindowForm>[] snapshot, bool syncOwner)
    {
        // The visible list omits minimized/hidden windows; only the agent knows which projections died.
        if (listed.ProjectedHwnds is { } active)
            foreach (var (hwnd, form) in snapshot)
                if (!active.Contains(hwnd) && projections.TryGetValue(hwnd, out var current) && current == form)
                    CloseGoneForm(hwnd, form.TargetPid);
        foreach (var window in listed.Windows)
        {
            if (!projections.TryGetValue(window.Hwnd, out var form) || form.TargetPid != window.Pid)
                continue;
            form.UpdateWindowMetadata(window.Title, null);
            if (syncOwner)
                form.SetOwnerRole(window.Owner);
        }
    }

    private Task ToggleActiveProjectionOwnerAsync() => RunProjectionActionAsync(() =>
    {
        if (FindForegroundProjection(GetForegroundWindow(), projections) is not { } active)
            return Task.CompletedTask;
        return ToggleOwnerAsync(active.Key, active.Value.OwnerRole, active.Value.TargetPid);
    });

    internal static KeyValuePair<long, ProjectedWindowForm>? FindForegroundProjection(
        nint foregroundHwnd, IEnumerable<KeyValuePair<long, ProjectedWindowForm>> openProjections)
    {
        if (foregroundHwnd == nint.Zero)
            return null;

        foreach (var projection in openProjections)
        {
            var form = projection.Value;
            if (!form.IsDisposed && !form.Disposing && form.IsHandleCreated && form.Handle == foregroundHwnd)
                return projection;
        }
        return null;
    }

    private async Task<Icon?> GetProjectionIconAsync(NamedPipeRpcConnection rpc, long hwnd)
    {
        try
        {
            var reply = await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.GetWindowIcon, hwnd: hwnd));
            if (!reply.Success)
                return null;
            var result = reply.ReadResult<GetWindowIconResult>();
            if (result.Hwnd != hwnd || result.IconPngBase64 is not { } png)
                return null;
            using var stream = new MemoryStream(Convert.FromBase64String(png));
            using var bitmap = new Bitmap(stream);
            if (bitmap.Size != new Size(32, 32))
                return null;
            var handle = bitmap.GetHicon();
            try
            {
                using var borrowed = Icon.FromHandle(handle);
                return (Icon)borrowed.Clone();
            }
            finally { DestroyIcon(handle); }
        }
        catch (Exception ex) when (IsOperational(ex) || ex is ArgumentException or FormatException)
        {
            Log($"Projection icon: {ex.Message}");
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint handle);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    private async Task RunProjectionActionAsync(Func<Task> action)
    {
        if (updating || m2Busy)
            return;
        m2Busy = true;
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsOperational(ex) || ex is ArgumentException) { Log($"Projection: {ex.Message}"); }
        finally { m2Busy = false; }
    }

    private void DismissTaskView(AgentTaskViewForm? source)
    {
        if (source is not null && ReferenceEquals(taskView, source) && !source.IsDisposed && !source.Disposing)
            source.Close();
    }

    private async Task OpenProjectionAsync(WindowInfo window, AgentTaskViewForm? source = null)
    {
        if (projections.TryGetValue(window.Hwnd, out var existing))
        {
            DismissTaskView(source);
            if (existing.WindowState == FormWindowState.Minimized)
                existing.WindowState = FormWindowState.Normal;
            existing.Activate();
            return;
        }
        var rpc = agentConnection ?? throw new InvalidOperationException("Handshake first.");
        var response = await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.StartProjection, hwnd: window.Hwnd, targetPid: window.Pid));
        if (HandleUnavailable(response, window.Hwnd, window.Pid)) return;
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
            form.UpdateWindowMetadata(window.Title, await GetProjectionIconAsync(rpc, window.Hwnd));
            if (updating || agentConnection != rpc)
                throw new OperationCanceledException();
            form.OpenTaskView += OpenTaskView;
            form.ReadOnlyClicked += () => Log("当前窗口由 Agent 托管（只读），按 Ctrl+Alt+T 或在任务栏缩略图点击“接管”即可操作");
            form.ToggleOwner += async () => await RunProjectionActionAsync(() => ToggleOwnerAsync(window.Hwnd, form.OwnerRole, window.Pid));
            var dispatcher = new SerialInputDispatcher((input, token) => ForwardProjectionAsync(rpc,
                RpcRequest.Create(RpcAction.SendWindowInput, hwnd: window.Hwnd, input: input, targetPid: window.Pid), token));
            form.InputEvent += dispatcher.Enqueue;
            form.Disposed += (_, _) => dispatcher.Dispose();
            form.ResizeRequested += async (width, height) => await ForwardProjectionAsync(rpc,
                RpcRequest.Create(RpcAction.ResizeWindow, hwnd: window.Hwnd, width: width, height: height, targetPid: window.Pid));
            projections.Add(window.Hwnd, form);
            form.FormClosed += async (_, _) =>
            {
                dispatcher.Dispose();
                projections.Remove(window.Hwnd);
                await StopProjectionAsync(rpc, window.Hwnd);
            };
            form.Show(); // No owner: a normal independent taskbar and Alt+Tab window.
            DismissTaskView(source);
            form.Activate();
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

    private async Task ForwardProjectionAsync(NamedPipeRpcConnection rpc, RpcRequest request, CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var response = await SendAgentAsync(rpc, request, token);
            if (token.IsCancellationRequested || HandleUnavailable(response, request.Hwnd!.Value, request.TargetPid!.Value)) return;
            if (!response.Success)
                LogProjectionRejection(request, response.Error);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsOperational(ex)) { Log($"{request.Action}: {ex.Message}"); }
    }

    private bool HandleUnavailable(RpcResponse response, long hwnd, int pid)
    {
        if (response.Error?.StartsWith("WINDOW_HIDDEN:", StringComparison.Ordinal) == true)
        {
            Log(response.Error);
            return true;
        }
        if (response.Error?.StartsWith("WINDOW_GONE:", StringComparison.Ordinal) != true) return false;
        CloseGoneForm(hwnd, pid);
        return true;
    }

    private void CloseGoneForm(long hwnd, int pid)
    {
        if (!projections.TryGetValue(hwnd, out var form) || form.TargetPid != pid) return;
        form.Close();
        Log("子会话窗口已关闭，已自动关闭投射窗");
    }

    private void LogProjectionRejection(RpcRequest request, string? error)
    {
        ref var last = ref (request.Action == RpcAction.ResizeWindow ? ref lastResizeRejection : ref lastInputRejection);
        if (last is { } timestamp && Stopwatch.GetElapsedTime(timestamp) < TimeSpan.FromSeconds(3))
            return;
        last = Stopwatch.GetTimestamp();
        Log($"{request.Action} rejected (HWND 0x{request.Hwnd:X}): {error}");
    }

    private async Task StopProjectionAsync(NamedPipeRpcConnection rpc, long hwnd)
    {
        if (agentConnection != rpc)
            return;
        try { (await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.StopProjection, hwnd: hwnd))).ReadResult<StopProjectionResult>(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsOperational(ex)) { Log($"Stop projection: {ex.Message}"); }
    }

    private async Task ToggleOwnerAsync(long hwnd, OwnerRole owner, int pid)
    {
        var rpc = agentConnection ?? throw new InvalidOperationException("Handshake first.");
        var next = owner == OwnerRole.Human ? OwnerRole.Agent : OwnerRole.Human;
        var response = await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.SetWindowOwner, hwnd: hwnd, owner: next, targetPid: pid));
        if (HandleUnavailable(response, hwnd, pid)) return;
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
        ShowConsole();
        UpdateUi();
    }

    private async Task<bool> ResetChildSessionAsync(CancellationToken token, int? expectedSessionId = null)
    {
        token.ThrowIfCancellationRequested();
        RefreshWts();
        var targetSession = childSession;
        // Explicit Reset still targets the current session. Automatic Reset must never retarget.
        if (expectedSessionId is int expected && (targetSession != expected || expected <= 0 || expected == parentSession))
            return false;

        // Discard this ActiveX instance so a late disconnect event cannot affect the retry.
        var staleView = view;
        view = null;
        ResetConnection();
        if (workspace.State != WorkspaceState.Disconnected)
            workspace.Disconnect();
        try { staleView?.Disconnect(); }
        catch (Exception ex) when (IsOperational(ex)) { Log($"RDP disconnect during reset: {ex.Message}"); }
        try { staleView?.Dispose(); }
        catch (Exception ex) when (IsOperational(ex)) { Log($"ActiveX cleanup: {ex.Message}"); }

        if (targetSession is not > 0 || targetSession == parentSession)
        {
            Log("No active child session to log off.");
            return false;
        }
        Log($"Logging off child session {targetSession} so the next connection starts a fresh Agent...");
        var loggedOff = await Task.Run<bool?>(() =>
        {
            if (expectedSessionId is not null && wts.GetChildSessionId() != expectedSessionId)
                return null;
            token.ThrowIfCancellationRequested();
            return wts.LogoffChildSession(targetSession.Value);
        }, token);
        token.ThrowIfCancellationRequested();
        RefreshWts();
        Log(loggedOff switch
        {
            true => $"Child session {targetSession} logged off.",
            false => $"Child session {targetSession} was already gone.",
            null => "Automatic reset skipped: the child session ID changed or disappeared before logoff."
        });
        return loggedOff == true;
    }
}
