using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.Host;

internal sealed partial class MainForm : Form
{
    protected override void WndProc(ref Message m)
    {
        FocusDiagnostics.Trace(this, m);
        base.WndProc(ref m);
    }

    private static readonly Color ConsoleBackground = Color.FromArgb(13, 17, 23);
    private static readonly Color Surface = Color.FromArgb(22, 27, 34);
    private static readonly Color SecondaryFill = Color.FromArgb(33, 38, 45);
    private static readonly Color Border = Color.FromArgb(48, 54, 61);
    private static readonly Color PrimaryText = Color.FromArgb(230, 237, 243);
    private static readonly Color SecondaryText = Color.FromArgb(139, 148, 158);
    private static readonly Color LogBackground = Color.FromArgb(11, 15, 20);
    private readonly Font consoleFont = new("Segoe UI", 9.5f);
    private readonly Font brandFont = new("Segoe UI Semibold", 16f);
    private readonly Font logFont = new("Consolas", 9f);
    private readonly Icon? applicationIcon;
    private Image? heroImage;

#if DEBUG
    internal static bool IsDebugBuild => true;
#else
    internal static bool IsDebugBuild => false;
#endif

    internal static class UiVisibility
    {
        internal static bool ShowDebugControls(bool isDebugBuild) => isDebugBuild;
        internal static bool ShowEnable(bool isDebugBuild, bool? enabled) => isDebugBuild || enabled == false;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        const int immersiveDarkMode = 20;
        var dark = 1;
        try { _ = DwmSetWindowAttribute(Handle, immersiveDarkMode, ref dark, sizeof(int)); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);

    private const string RunOnceKey = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private readonly WtsChildSessionService wts = new();
    private readonly WorkspaceStateMachine workspace = new($"MiroWorld-Agent-S{WtsChildSessionService.CurrentSessionId}");
    private readonly CancellationTokenSource lifetime = new();
    private readonly System.Windows.Forms.Timer connectionTimeout = new() { Interval = 45000 };
    private readonly int parentSession = WtsChildSessionService.CurrentSessionId;
    private readonly string userSid = WtsChildSessionService.CurrentUser.Value;
    private readonly string agentPath = Path.Combine(AppContext.BaseDirectory, "MiroWorld.SessionAgent.exe");
    private readonly Panel viewport = new() { Dock = DockStyle.Fill, BackColor = Color.Black };
    private readonly Label childStatus = new() { AutoSize = true, Padding = new Padding(10, 6, 10, 6) };
    private readonly Label diagnostics = new() { AutoSize = true, Padding = new Padding(5) };
    private readonly TextBox log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Vertical, WordWrap = false, TabStop = false };
    private readonly Button enable = new() { Text = "启用工作区 (UAC)", AutoSize = true };
    private readonly Button connect = new() { Text = "连接工作区", AutoSize = true };
    private readonly Button reconnect = new() { Text = "Disconnect / Reconnect", AutoSize = true };
    private readonly Button resetChild = new() { Text = "重置工作区", AutoSize = true };
    private readonly Button mode = new() { AutoSize = true };
    private readonly Button handshake = new() { Text = "Start Agent / Handshake", AutoSize = true };
    private readonly Button heartbeat = new() { Text = "Heartbeat", AutoSize = true };
    private readonly Button notepad = new() { Text = "Launch Notepad (RPC)", AutoSize = true };
    private readonly Button shutdown = new() { Text = "Shutdown Agent", AutoSize = true };
    private readonly Button copyCommand = new() { Text = "Copy Agent Command", AutoSize = true };
    private RdpChildSessionHost? view;
    private HandshakeResult? agent;
    private int? childSession;
    private bool? enabled;
    private bool busy;
    private bool disconnecting;
    private bool agentRunOnceRegistered;
    private CancellationTokenSource? connection;

    private Task? autoHandshake;
    private readonly SemaphoreSlim handshakeGate = new(1, 1);

    public MainForm(LaunchCliOptions options)
    {
        Text = "MiroWorld";
        applicationIcon = LoadApplicationIcon();
        Icon = applicationIcon ?? SystemIcons.Application;
        ShowInTaskbar = !options.StartInTray;
        Size = new Size(1120, 780);
        MinimumSize = new Size(680, 480);
        BackColor = ConsoleBackground;
        ForeColor = PrimaryText;
        Font = consoleFont;

        checkUpdatesButton.Text = "检查更新";
        childStatus.BackColor = SecondaryFill;
        childStatus.Margin = new Padding(4, 5, 8, 3);
        diagnostics.ForeColor = SecondaryText;
        log.BackColor = LogBackground;
        log.ForeColor = SecondaryText;
        log.Font = logFont;
        log.BorderStyle = BorderStyle.None;

        var toolbar = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill,
            BackColor = Surface, Padding = new Padding(8), Margin = new Padding(0, 0, 0, 8) };
        toolbar.Controls.AddRange([childStatus, enable, connect, resetChild, taskViewButton, hideToTray,
            contextMenuButton, checkUpdatesButton, copyMcpConfig, reconnect, mode, handshake, heartbeat, notepad, shutdown, copyCommand]);
        var diagnosticBar = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill,
            BackColor = Surface, Padding = new Padding(8, 2, 8, 2), Margin = new Padding(0, 8, 0, 0) };
        diagnosticBar.Controls.AddRange([diagnostics, copyCuaToken]);
        diagnosticBar.SizeChanged += (_, _) => diagnostics.MaximumSize = new Size(
            Math.Max(1, diagnosticBar.ClientSize.Width - diagnosticBar.Padding.Horizontal - diagnostics.Margin.Horizontal), 0);
        foreach (var button in toolbar.Controls.OfType<Button>().Append(copyCuaToken))
            StyleButton(button, primary: button == connect);
        foreach (var button in new[] { heartbeat, notepad, shutdown, copyCommand, copyCuaToken, reconnect, handshake, mode })
            button.Visible = UiVisibility.ShowDebugControls(IsDebugBuild);

        var logPanel = new Panel { Dock = DockStyle.Fill, BackColor = LogBackground, Padding = new Padding(12, 8, 12, 8), Margin = Padding.Empty };
        logPanel.Controls.Add(log);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(12) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 155));
        layout.Controls.Add(CreateHeader(), 0, 0);
        layout.Controls.Add(toolbar, 0, 1);
        viewport.Margin = Padding.Empty;
        layout.Controls.Add(viewport, 0, 2);
        layout.Controls.Add(diagnosticBar, 0, 3);
        layout.Controls.Add(logPanel, 0, 4);
        Controls.Add(layout);

        Shown += (_, _) =>
        {
            ClearOwnedRunOnce();
            RefreshWts();
            hotkey = new GlobalHotkeyManager(ToggleTaskView, Log);
            hotkey.Register(2, Keys.T, () => _ = ToggleActiveProjectionOwnerAsync());
            StartUnityServices();
            StartUpdateChecks();
            if (options.StartInTray)
                HideConsoleToTray();
            if (options.OpenTargetPath is { } path)
                BeginInvoke(() => _ = OpenTargetForAgentAsync(path));
        };
        taskViewButton.Click += (_, _) => ToggleTaskView();
        keepAlive.Tick += async (_, _) => await KeepAgentAliveAsync();
        enable.Click += async (_, _) => await RunUiAsync(async () =>
        {
            try { await wts.EnableChildSessionsWithUac(); }
            finally { if (!IsDisposed) RefreshWts(); }
        });
        connect.Click += (_, _) => ConnectSession(reconnecting: false);
        reconnect.Click += (_, _) =>
        {
            if (workspace.IsConnected || workspace.State == WorkspaceState.Connecting)
                DisconnectSession();
            else
                ConnectSession(reconnecting: true);
        };
        resetChild.Click += async (_, _) => await RunUiAsync(() => ResetChildSessionAsync(lifetime.Token));
        mode.Click += async (_, _) => await RunUiAsync(() => SetInteractiveModeAsync(workspace.State == WorkspaceState.ConnectedReadOnly));
        handshake.Click += async (_, _) => await RunUiAsync(() => HandshakeAsync());
        heartbeat.Click += async (_, _) => await RunUiAsync(() => CallAgentAsync(RpcAction.Heartbeat));
        notepad.Click += async (_, _) => await RunUiAsync(() => CallAgentAsync(RpcAction.LaunchApp, "notepad"));
        shutdown.Click += async (_, _) => await RunUiAsync(() => CallAgentAsync(RpcAction.Shutdown));
        copyCommand.Click += async (_, _) => await RunUiAsync(() =>
        {
            Clipboard.SetText(AgentCommand);
            Log("Copied the command for manual startup. Child clipboard redirection stays disabled.");
            return Task.CompletedTask;
        });
        connectionTimeout.Tick += (_, _) => Fault(disconnecting ? "RDP disconnect timed out." : "Child logon timed out.");
        UpdateUi();
    }

    private static Icon? LoadApplicationIcon()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "assets", "miroworld.ico");
        try
        {
            if (File.Exists(path))
                return new Icon(path);
        }
        catch (Exception ex) when (IsOperational(ex)) { }

        try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
        catch (Exception ex) when (IsOperational(ex)) { return null; }
    }

    private Panel CreateHeader()
    {
        var header = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Margin = Padding.Empty };
        header.Controls.Add(new Label { Text = "MiroWorld", Font = brandFont, AutoSize = true, Location = new Point(15, 7) });
        header.Controls.Add(new Label { Text = "Agent 工作区", ForeColor = SecondaryText, AutoSize = true, Location = new Point(17, 37) });

        var heroPath = Path.Combine(AppContext.BaseDirectory, "assets", "miroworld-hero.png");
        if (File.Exists(heroPath))
        {
            try
            {
                using var source = Image.FromFile(heroPath);
                heroImage = new Bitmap(source);
                header.Controls.Add(new PictureBox { Image = heroImage, Dock = DockStyle.Right, Width = 250,
                    SizeMode = PictureBoxSizeMode.Zoom, TabStop = false });
            }
            catch (Exception ex) when (IsOperational(ex) || ex is OutOfMemoryException)
            {
                // GDI+ can report an invalid image as an out-of-memory error; the text header still works.
            }
        }
        return header;
    }

    private static void StyleButton(Button button, bool primary)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = Border;
        button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(59, 130, 246) : Border;
        button.UseVisualStyleBackColor = false;
        button.BackColor = primary ? Color.FromArgb(37, 99, 235) : SecondaryFill;
        button.ForeColor = primary ? Color.White : PrimaryText;
        button.Padding = new Padding(12, 6, 12, 6);
    }

    private string RunOnceValue => $"{RunOnceCleanup.ValuePrefix}{workspace.AgentPipeName}";
    private string AgentCommand => $"\"{agentPath}\" --pipe {workspace.AgentPipeName} --parent-session {parentSession.ToString(CultureInfo.InvariantCulture)}";

    private void RegisterAgentRunOnce()
    {
        var command = $"{AgentCommand} --only-if-not-session {parentSession.ToString(CultureInfo.InvariantCulture)}";
        if (command.Length > 260)
        {
            Log("Agent RunOnce fallback unavailable: command exceeds the 260-character limit.");
            return;
        }
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunOnceKey);
            key.SetValue(RunOnceValue, command, RegistryValueKind.String);
            agentRunOnceRegistered = true;
            Log("Registered the same-user RunOnce fallback for Windows logon.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log($"Could not register the Agent RunOnce fallback: {ex.Message}");
        }
    }

    private void ClearAgentRunOnce()
    {
        if (!agentRunOnceRegistered)
            return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunOnceKey, writable: true);
            key?.DeleteValue(RunOnceValue, throwOnMissingValue: false);
            agentRunOnceRegistered = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log($"Could not clear the Agent RunOnce fallback: {ex.Message}");
        }
    }

    private bool ClearOwnedRunOnce()
    {
        try
        {
            RunOnceCleanup.ClearOwnedEntries();
            agentRunOnceRegistered = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            Log($"Could not clear stale Agent RunOnce entries: {ex.Message}");
            return false;
        }
    }

    private void RefreshWts()
    {
        try { enabled = wts.IsEnabled(); }
        catch (Exception ex) when (IsOperational(ex)) { enabled = null; Log($"WTS status: {ex.Message}"); }
        try { childSession = enabled == true ? wts.GetChildSessionId() : null; }
        catch (Exception ex) when (IsOperational(ex)) { childSession = null; Log($"WTS child session ID: {ex.Message}"); }
        UpdateUi();
    }

    private RdpChildSessionHost CreateView()
    {
        foreach (var clsid in RdpChildSessionHost.ProbeRegisteredClasses())
        {
            var candidate = new RdpChildSessionHost(clsid) { Dock = DockStyle.Fill, FallbackFocusTarget = log };
            try
            {
                var init = (ISupportInitialize)candidate;
                init.BeginInit();
                viewport.Controls.Add(candidate);
                init.EndInit();
                candidate.EnsureAvailable();
                candidate.Diagnostic += message => { if (view == candidate) Log(message); };
                candidate.TransportConnected += () =>
                {
                    if (view != candidate || disconnecting || workspace.State != WorkspaceState.Connecting)
                        return;
                    RefreshWts();
                    // Reconnecting to an already-logged-on (Disc) child session fires OnConnected without OnLoginComplete.
                    if (childSession is > 0 && childSession != parentSession)
                    {
                        connectionTimeout.Stop();
                        workspace.ConfirmConnected();
                        Log($"Reattached to existing child session {childSession} (read-only). Successful reconnects: {workspace.ReconnectCount}.");
                        UpdateUi();
                        autoHandshake = RunUiAsync(AutoHandshakeAsync);
                    }
                };
                candidate.LoginCompleted += () =>
                {
                    if (view != candidate || disconnecting || updating)
                        return;
                    if (workspace.State == WorkspaceState.Connecting)
                    {
                        connectionTimeout.Stop();
                        workspace.ConfirmConnected();
                        RefreshWts();
                        Log($"Child login complete (read-only). Successful reconnects: {workspace.ReconnectCount}.");
                        autoHandshake = RunUiAsync(AutoHandshakeAsync);
                    }
                    else
                    {
                        RefreshWts();
                    }
                };
                candidate.SessionDisconnected += reason =>
                {
                    if (view != candidate)
                        return;
                    var wasRequested = disconnecting;
                    ResetConnection();
                    if (workspace.State != WorkspaceState.Disconnected)
                    {
                        if (!wasRequested && workspace.State == WorkspaceState.Connecting)
                            workspace.Fail();
                        else
                            workspace.Disconnect();
                    }
                    Log($"RDP disconnected (reason {reason}).");
                    RefreshWts();
                };
                candidate.FatalError += code => { if (view == candidate) Fault($"RDP fatal error: {code}."); };
                Log($"ActiveX class: {candidate.ClassId:B}.");
                return candidate;
            }
            catch (Exception ex) when (IsOperational(ex))
            {
                candidate.Dispose();
                Log($"ActiveX {clsid:B} unavailable: {ex.Message}");
            }
        }
        throw new InvalidOperationException("No supported x64 RDP ActiveX control could be activated.");
    }

    private void ConnectSession(bool reconnecting)
    {
        if (updating)
            return;
        RefreshWts();
        if (enabled != true)
            return;
        workspace.BeginConnect();
        connection = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        UpdateUi();
        try
        {
            view ??= CreateView();
            if (File.Exists(agentPath))
            {
                view.SetInitialProgram(AgentCommand, AppContext.BaseDirectory);
                RegisterAgentRunOnce();
            }
            else
            {
                view.SetInitialProgram(null, null);
                Log($"Missing agent executable: {agentPath}");
            }
            if (reconnecting)
                view.Reconnect();
            else
                view.Connect();
            connectionTimeout.Start();
            Log($"Frame-buffer redirection: {FrameBufferStatus}.");
        }
        catch (Exception ex) when (IsOperational(ex)) { Fault($"RDP connection failed: {ex.Message}"); }
        UpdateUi();
    }

    private void DisconnectSession()
    {
        disconnecting = true;
        ClearAgentRunOnce();
        connection?.Cancel();
        ResetAgentConnection();
        UpdateUi();
        try
        {
            if (workspace.IsConnected)
                workspace.SetInteractive(false);
            view!.Disconnect();
            connectionTimeout.Stop();
            connectionTimeout.Start();
        }
        catch (Exception ex) when (IsOperational(ex)) { Fault($"RDP disconnect failed: {ex.Message}"); }
        UpdateUi();
    }

    private void ResetConnection()
    {
        ClearAgentRunOnce();
        connectionTimeout.Stop();
        connection?.Cancel();
        connection?.Dispose();
        connection = null;
        autoHandshake = null;
        ResetAgentConnection();
        disconnecting = false;
    }

    private void Fault(string message)
    {
        ResetConnection();
        if (workspace.IsConnected || workspace.State == WorkspaceState.Connecting)
            workspace.Fail();
        var failed = view;
        view = null;
        try { failed?.Dispose(); }
        catch (Exception ex) when (IsOperational(ex)) { Log($"ActiveX cleanup: {ex.Message}"); }
        Log(message);
        RefreshWts();
    }

    private async Task AutoHandshakeAsync()
    {
        if (connection is not { } active)
            return;
        var disconnected = active.Token;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var interval = TimeSpan.FromMilliseconds(1500);
        Log("Waiting up to 20 seconds for the child Agent pipe.");
        try
        {
            while (!deadline.IsCancellationRequested && agentConnection is null)
            {
                var started = Stopwatch.GetTimestamp();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                attempt.CancelAfter(interval);
                try
                {
                    if (wts.GetChildSessionId() is > 0)
                    {
                        await ProbeHandshakeAsync(attempt.Token);
                        return;
                    }
                }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
                catch (IOException) when (agentConnection is null) { }
                var remaining = interval - Stopwatch.GetElapsedTime(started);
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        if (!disconnected.IsCancellationRequested && agentConnection is null)
            LogHandshakeFallback();
    }

    private async Task HandshakeAsync(CancellationToken token = default)
    {
        if (connection is not { } active)
            return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(active.Token, token);
        deadline.CancelAfter(RpcTimeout);
        try { await ProbeHandshakeAsync(deadline.Token); }
        catch (OperationCanceledException) when (!active.IsCancellationRequested && !token.IsCancellationRequested) { LogHandshakeFallback(); }
    }

    private void LogHandshakeFallback()
    {
        Log(agentRunOnceRegistered
            ? "Agent probe timed out. The RunOnce fallback only runs at Windows logon, not on a plain reconnect."
            : "Agent probe timed out. No RunOnce fallback is registered.");
        Log("Manual fallback: take over and run this command in the child desktop, then retry Handshake:");
        Log(AgentCommand);
    }

    private async Task ProbeHandshakeAsync(CancellationToken token)
    {
        await handshakeGate.WaitAsync(token);
        try { await HandshakeCoreAsync(token); }
        finally { handshakeGate.Release(); }
    }

    private async Task HandshakeCoreAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (agentConnection is not null)
        {
            Log("Agent connection is already verified.");
            return;
        }
        RefreshWts();
        var expected = RequireChildSession();
        var client = new NamedPipeRpcClient(workspace.AgentPipeName, expected);
        NamedPipeRpcConnection? pending = null;
        try
        {
            pending = await client.ConnectAsync(RpcTimeout, token);
            var response = await pending.SendAsync(RpcRequest.Create(RpcAction.Handshake), RpcTimeout, token);
            token.ThrowIfCancellationRequested();
            var identity = response.ReadResult<HandshakeResult>();
            if (identity.SessionId != expected || identity.Pid != pending.ServerPid || identity.UserSid != userSid ||
                string.IsNullOrWhiteSpace(identity.Version))
                throw new UnauthorizedAccessException("Agent PID, session or User SID verification failed.");
            agent = identity;
            cuaCommands?.InvalidateAll();
            agentConnection = pending;
            pending = null;
            keepAlive.Start();
            ClearAgentRunOnce();
            Log($"Handshake: PID {identity.Pid}, session {identity.SessionId}, User SID matches, version {identity.Version}.");
            if (workspace.State == WorkspaceState.ConnectedInteractive)
                await SyncInputOwnerAsync(OwnerRole.Human);
        }

        finally { pending?.Dispose(); }
    }

    private async Task CallAgentAsync(RpcAction action, string? key = null)
    {
        var rpc = agentConnection ?? throw new InvalidOperationException("Handshake first.");
        var response = await SendAgentAsync(rpc, RpcRequest.Create(action, key));
        if (!response.Success)
        {
            Log($"{action} rejected: {response.Error}");
            return;
        }
        switch (action)
        {
            case RpcAction.Heartbeat:
                var beat = VerifyHeartbeat(response);
                Log($"Heartbeat: {beat.TimestampUtc:O}, session {beat.SessionId}.");
                break;
            case RpcAction.LaunchApp:
                Log($"LaunchApp ({key}): PID {response.ReadResult<LaunchAppResult>().Pid}, child session {agent!.SessionId}.");
                break;
            case RpcAction.Shutdown:
                if (!response.ReadResult<ShutdownResult>().Accepted)
                    throw new InvalidDataException("Agent did not accept shutdown.");
                ResetAgentConnection();
                Log("Agent shutdown acknowledged.");
                break;
        }
    }

    private int RequireChildSession()
    {
        var actual = wts.GetChildSessionId();
        if (actual is null || actual <= 0 || actual == parentSession)
            throw new InvalidOperationException("WTS has not reported a distinct child session.");
        childSession = actual;
        return actual.Value;
    }

    private async Task RunUiAsync(Func<Task> action)
    {
        if (updating)
            return;
        busy = true;
        UpdateUi();
        try { await action(); }
        catch (OperationCanceledException) { Log("RPC canceled or timed out."); }
        catch (Exception ex) when (IsOperational(ex)) { Log(ex.Message); }
        finally { busy = false; if (!IsDisposed) UpdateUi(); }
    }

    private static bool IsOperational(Exception ex) => ex is ExternalException or InvalidOperationException
        or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
        or System.Text.Json.JsonException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    private string FrameBufferStatus => view?.FrameBufferRedirectionSupported switch
    {
        true => "setting accepted", false => "unsupported (fallback)", _ => "disabled (default)"
    };

    private void UpdateUi()
    {
        var connected = workspace.IsConnected && !disconnecting && !updating;
        var canChangeSession = !updating && !launchInProgress;
        enable.Visible = UiVisibility.ShowEnable(IsDebugBuild, enabled);
        enable.Enabled = enabled == false && !busy && canChangeSession;
        connect.Enabled = canChangeSession && enabled == true && (workspace.State is WorkspaceState.Disconnected or WorkspaceState.Faulted) && !busy;
        reconnect.Enabled = canChangeSession && enabled == true && !disconnecting && (workspace.State == WorkspaceState.Connecting || connected ||
            ((workspace.State is WorkspaceState.Disconnected or WorkspaceState.Faulted) && !busy));
        resetChild.Enabled = canChangeSession && enabled == true && childSession is > 0 && childSession != parentSession && !busy && !disconnecting;
        mode.Enabled = connected;
        mode.Text = workspace.State == WorkspaceState.ConnectedInteractive ? "Mode: Take Over / Release" : "Mode: Read-Only / Take Over";
        handshake.Enabled = connected && !busy;
        heartbeat.Enabled = notepad.Enabled = shutdown.Enabled = connected && agent is not null && !busy;
        copyCommand.Enabled = connected && !busy;
        childStatus.Text = $"Child Session: {(enabled is true ? "Enabled" : enabled is false ? "Disabled" : "Unknown")}";
        diagnostics.Text = $"Parent Session ID: {parentSession}   Child Session ID: {childSession?.ToString() ?? "-"}   " +
            $"User SID: {(agent is null ? "not verified" : "match")}   State: {workspace.State}   " +
            $"Input: {(view?.IsInteractive == true ? "Interactive" : "Read-Only")}   Reconnects: {workspace.ReconnectCount}\r\n" +
            $"EnableFrameBufferRedirection: {FrameBufferStatus}   CUA: {cua?.Address.AbsoluteUri ?? "unavailable"}";
    }

    private void Log(string message)
    {
        if (IsDisposed || Disposing)
            return;
        if (log.TextLength > 40000)
            log.Clear();
        log.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
    }

    internal static bool TryLogoffChildSessionOnExit(int parentSessionId, Func<int?> getChildSessionId,
        Func<int, bool> logoffSession, TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero)
            return false;

        using var deadline = new CancellationTokenSource();
        var token = deadline.Token;
        try
        {
            deadline.CancelAfter(timeout);
            return Task.Run(() =>
            {
                if (getChildSessionId() is not { } targetSession || targetSession <= 0 || targetSession == parentSessionId)
                    return false;

                // A native lookup can finish after the shutdown deadline. Do not start logoff then.
                return !token.IsCancellationRequested && logoffSession(targetSession);
            }, token).WaitAsync(token).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentOutOfRangeException
            or AggregateException or TimeoutException or OverflowException or OperationCanceledException)
        {
            return false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        var releaseUiResources = disposing && !IsDisposed;
        if (disposing && !lifetime.IsCancellationRequested)
        {
            lifetime.Cancel();
            try { view?.Disconnect(); }
            catch (Exception ex) when (IsOperational(ex)) { }
            ResetConnection();
            ClearOwnedRunOnce();
            updateTimer.Dispose();
            hotkey?.Dispose();
            StopUnityServices();
            keepAlive.Dispose();
            TryLogoffChildSessionOnExit(parentSession, () => wts.GetChildSessionId(), wts.LogoffChildSession,
                TimeSpan.FromSeconds(5));
            connectionTimeout.Dispose();
            lifetime.Dispose();
        }
        base.Dispose(disposing);
        if (releaseUiResources)
        {
            applicationIcon?.Dispose();
            heroImage?.Dispose();
            consoleFont.Dispose();
            brandFont.Dispose();
            logFont.Dispose();
        }
    }
}
