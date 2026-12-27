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

    private readonly Font consoleFont = new("Segoe UI", 9.5f);
    private readonly Font brandFont = new("Segoe UI Semibold", 16f);
    private readonly Font subtitleFont = new("Segoe UI", 9f);
    private readonly Font diagnosticsFont = new("Segoe UI", 8.5f);
    private readonly Font logHeaderFont = new("Segoe UI Semibold", 9f);
    private readonly Font logFont = new("Consolas", 9f);
    private readonly Icon? applicationIcon;
    private readonly Image? brandImage;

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
        MaterialTheme.SetWindowAttribute(Handle, 20, 1); // DWMWA_USE_IMMERSIVE_DARK_MODE
        MaterialTheme.SetWindowAttribute(Handle, 35, 0x00181311); // DWMWA_CAPTION_COLOR (COLORREF)
    }

    private const string RunOnceKey = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private readonly WtsChildSessionService wts = new();
    private readonly WorkspaceStateMachine workspace = new($"MiroWorld-Agent-S{WtsChildSessionService.CurrentSessionId}");
    private readonly CancellationTokenSource lifetime = new();
    private const int ChildLogonTimeout = 45000;
    private const int ManualLogonTimeout = 180_000;
    private readonly System.Windows.Forms.Timer connectionTimeout = new() { Interval = ChildLogonTimeout };
    private readonly System.Windows.Forms.Timer logonStallTimer = new() { Interval = 9000 };
    private readonly int parentSession = WtsChildSessionService.CurrentSessionId;
    private readonly string userSid = WtsChildSessionService.CurrentUser.Value;
    private readonly string agentPath = Path.Combine(AppContext.BaseDirectory, "MiroWorld.SessionAgent.exe");
    private readonly Panel viewport = new() { Dock = DockStyle.Fill, BackColor = MaterialTheme.SurfaceContainerLowest };
    private readonly MaterialStatusChip childStatus = new() { AutoSize = true };
    private readonly Label viewportEmptyState = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Padding = new Padding(16),
        ForeColor = MaterialTheme.OnSurfaceVariant,
        Text = "点击「连接工作区」或在任意文件右键选择「为 Agent 打开」"
    };
    private readonly Label diagnostics = new() { AutoSize = true, Padding = new Padding(5) };
    private readonly TextBox log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Vertical, WordWrap = false, TabStop = false };
    private readonly MaterialButton enable = new() { Variant = MaterialButtonVariant.FilledTonal, Text = "启用工作区 (UAC)" };
    private readonly MaterialButton connect = new() { Variant = MaterialButtonVariant.Filled, Text = "连接工作区" };
    private readonly MaterialButton credentialConnect = new() { Variant = MaterialButtonVariant.Outlined, Text = "凭据登录" };
    private readonly MaterialButton reconnect = new() { Text = "Disconnect / Reconnect" };
    private readonly MaterialButton resetChild = new() { Text = "重置工作区" };
    private readonly MaterialButton mode = new();
    private readonly MaterialButton handshake = new() { Text = "Start Agent / Handshake" };
    private readonly MaterialButton heartbeat = new() { Text = "Heartbeat" };
    private readonly MaterialButton notepad = new() { Text = "Launch Notepad (RPC)" };
    private readonly MaterialButton shutdown = new() { Text = "Shutdown Agent" };
    private readonly MaterialButton copyCommand = new() { Text = "Copy Agent Command" };
    private RdpChildSessionHost? view;
    private HandshakeResult? agent;
    private int? childSession;
    private bool? enabled;
    private bool busy;
    private bool disconnecting;
    private bool credentialFallbackAttempted;
    private bool interactiveLogonPending;
    private bool agentRunOnceRegistered;
    private CancellationTokenSource? connection;

    private Task? autoHandshake;
    private readonly SemaphoreSlim handshakeGate = new(1, 1);

    public MainForm(LaunchCliOptions options)
    {
        Text = "MiroWorld";
        applicationIcon = LoadApplicationIcon();
        Icon = applicationIcon ?? SystemIcons.Application;
        brandImage = MaterialTheme.LoadBrandIcon() ?? (applicationIcon ?? SystemIcons.Application).ToBitmap();
        ShowInTaskbar = !options.StartInTray;
        Size = new Size(1120, 780);
        MinimumSize = new Size(680, IsDebugBuild ? 700 : 600);
        BackColor = MaterialTheme.Surface;
        ForeColor = MaterialTheme.OnSurface;
        Padding = new Padding(20);
        Font = consoleFont;

        checkUpdatesButton.Text = "检查更新";
        foreach (var button in new[] { heartbeat, notepad, shutdown, copyCommand, copyCuaToken, reconnect, handshake, mode })
            button.Visible = UiVisibility.ShowDebugControls(IsDebugBuild);

        Controls.Add(CreateConsoleLayout());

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
        credentialConnect.Click += (_, _) => ConnectSession(reconnecting: false, promptForCredentials: true);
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
        logonStallTimer.Tick += (_, _) => HandleChildLogonFallback();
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

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? subAppName, string? subIdList);

    private TableLayoutPanel CreateConsoleLayout()
    {
        var toolbar = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top,
            BackColor = MaterialTheme.SurfaceContainer
        };
        toolbar.Controls.AddRange([connect, credentialConnect, taskViewButton, resetChild, copyMcpConfig, contextMenuButton,
            hideToTray, checkUpdatesButton, enable, reconnect, mode, handshake, heartbeat, notepad, shutdown, copyCommand]);
        var actionCard = new MaterialCard
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
            Padding = new Padding(16, 12, 16, 12), Margin = new Padding(0, 12, 0, 0)
        };
        actionCard.Controls.Add(toolbar);

        var viewportCard = new MaterialCard
        {
            Dock = DockStyle.Fill, Padding = new Padding(12), Margin = new Padding(0, 12, 0, 0)
        };
        viewport.Controls.Add(viewportEmptyState);
        viewportCard.Controls.Add(viewport);

        diagnostics.Font = diagnosticsFont;
        diagnostics.ForeColor = MaterialTheme.OnSurfaceVariant;
        var diagnosticBar = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Fill, BackColor = MaterialTheme.Surface,
            Margin = new Padding(0, 6, 0, 6)
        };
        diagnosticBar.Visible = UiVisibility.ShowDebugControls(IsDebugBuild);
        diagnosticBar.Controls.AddRange([diagnostics, copyCuaToken]);
        diagnosticBar.SizeChanged += (_, _) => diagnostics.MaximumSize = new Size(
            Math.Max(1, diagnosticBar.ClientSize.Width - diagnostics.Margin.Horizontal), 0);

        log.BackColor = MaterialTheme.SurfaceContainerLow;
        log.ForeColor = MaterialTheme.OnSurfaceVariant;
        log.Font = logFont;
        log.BorderStyle = BorderStyle.None;
        log.HandleCreated += (_, _) =>
        {
            try { _ = SetWindowTheme(log.Handle, "DarkMode_Explorer", null); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        };
        var logCard = new MaterialCard
        {
            Dock = DockStyle.Fill, CardFillColor = MaterialTheme.SurfaceContainerLow,
            Padding = new Padding(16, 10, 16, 12), Margin = Padding.Empty
        };
        var logLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, BackColor = MaterialTheme.SurfaceContainerLow,
            ColumnCount = 1, RowCount = 2
        };
        logLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        logLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        logLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        logLayout.Controls.Add(new Label
        {
            Text = "运行日志", AutoSize = true, Margin = new Padding(0, 0, 0, 6),
            Font = logHeaderFont, ForeColor = MaterialTheme.OnSurfaceVariant
        }, 0, 0);
        log.Margin = Padding.Empty;
        logLayout.Controls.Add(log, 0, 1);
        logCard.Controls.Add(logLayout);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var logRow = new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(150));
        layout.RowStyles.Add(logRow);
        HandleCreated += (_, _) => logRow.Height = LogicalToDeviceUnits(150);
        DpiChanged += (_, _) => logRow.Height = LogicalToDeviceUnits(150);
        layout.Controls.Add(CreateTopAppBar(), 0, 0);
        layout.Controls.Add(actionCard, 0, 1);
        layout.Controls.Add(viewportCard, 0, 2);
        layout.Controls.Add(diagnosticBar, 0, 3);
        layout.Controls.Add(logCard, 0, 4);
        return layout;
    }

    private TableLayoutPanel CreateTopAppBar()
    {
        var bar = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1,
            BackColor = MaterialTheme.Surface, Margin = Padding.Empty
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var icon = new PictureBox
        {
            Image = brandImage, SizeMode = PictureBoxSizeMode.Zoom, Anchor = AnchorStyles.Left, TabStop = false
        };
        void ScaleIcon()
        {
            icon.Size = LogicalToDeviceUnits(new Size(44, 44));
            icon.Margin = new Padding(0, 0, LogicalToDeviceUnits(12), 0);
        }
        ScaleIcon();
        HandleCreated += (_, _) => ScaleIcon();
        DpiChanged += (_, _) => ScaleIcon();
        bar.Controls.Add(icon, 0, 0);
        var titleBlock = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Anchor = AnchorStyles.Left, Margin = Padding.Empty
        };
        titleBlock.Controls.Add(new Label { Text = "MiroWorld", Font = brandFont, AutoSize = true, Margin = Padding.Empty });
        titleBlock.Controls.Add(new Label
        {
            Text = "Agent 独立工作区", Font = subtitleFont, ForeColor = MaterialTheme.OnSurfaceVariant,
            AutoSize = true, Margin = Padding.Empty
        });
        bar.Controls.Add(titleBlock, 1, 0);
        childStatus.Anchor = AnchorStyles.Right;
        childStatus.Margin = Padding.Empty;
        bar.Controls.Add(childStatus, 2, 0);
        return bar;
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
                    if (childSession is > 0 && childSession != parentSession && wts.IsChildSessionLoggedOn(childSession.Value))
                    {
                        if (!CompleteChildLogon(candidate))
                            return;
                        Log($"Reattached to existing child session {childSession} (read-only). Successful reconnects: {workspace.ReconnectCount}.");
                        UpdateUi();
                        autoHandshake = RunUiAsync(AutoHandshakeAsync);
                    }
                    else if (!credentialFallbackAttempted && !interactiveLogonPending)
                    {
                        logonStallTimer.Start();
                    }
                };
                candidate.LogonError += code =>
                {
                    if (view == candidate && workspace.State == WorkspaceState.Connecting &&
                        RdpChildSessionHost.IsLogonFailureCode(code) && !credentialFallbackAttempted && !interactiveLogonPending)
                        HandleChildLogonFallback();
                };
                candidate.LoginCompleted += () =>
                {
                    if (view != candidate || disconnecting || updating)
                        return;
                    if (workspace.State == WorkspaceState.Connecting)
                    {
                        if (!CompleteChildLogon(candidate))
                            return;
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
                    if (credentialFallbackAttempted)
                    {
                        // Do not reuse an ActiveX instance that may have held explicit credentials.
                        view = null;
                        try { candidate.Dispose(); }
                        catch (Exception ex) when (IsOperational(ex)) { Log("Could not release the previous RDP view cleanly."); }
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

    private void ConnectSession(bool reconnecting, bool promptForCredentials = false)
    {
        if (updating)
            return;
        RefreshWts();
        if (enabled != true)
            return;
        logonStallTimer.Stop();
        connectionTimeout.Interval = ChildLogonTimeout;
        interactiveLogonPending = credentialFallbackAttempted = false;
        workspace.BeginConnect();
        connection = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        UpdateUi();
        if (promptForCredentials)
        {
            HandleChildLogonFallback(startWithPrompt: true);
            return;
        }
        try { ConnectView(reconnecting); }
        catch (Exception ex) when (IsOperational(ex)) { Fault($"RDP connection failed: {ex.Message}"); }
        UpdateUi();
    }

    private void ConnectView(bool reconnecting, EphemeralRdpCredential? credential = null)
    {
        view ??= CreateView();
        if (File.Exists(agentPath))
        {
            view.SetInitialProgram(AgentCommand, AppContext.BaseDirectory);
            if (!agentRunOnceRegistered)
                RegisterAgentRunOnce();
        }
        else
        {
            view.SetInitialProgram(null, null);
            Log($"Missing agent executable: {agentPath}");
        }
        if (credential is not null)
            view.SetEphemeralCredentials(credential.Domain, credential.UserName, credential.Password);
        if (reconnecting)
            view.Reconnect();
        else
            view.Connect();
        if (workspace.State == WorkspaceState.Connecting)
            connectionTimeout.Start();
        Log($"Frame-buffer redirection: {FrameBufferStatus}.");
    }

    private bool CompleteChildLogon(RdpChildSessionHost candidate)
    {
        connectionTimeout.Stop();
        connectionTimeout.Interval = ChildLogonTimeout;
        logonStallTimer.Stop();
        interactiveLogonPending = false;
        candidate.ClearEphemeralCredentials();
        if (!candidate.SetInteractive(false))
        {
            Fault("Unable to release RDP input after child logon.");
            return false;
        }
        workspace.ConfirmConnected();
        return true;
    }

    private void HandleChildLogonFallback(bool startWithPrompt = false)
    {
        logonStallTimer.Stop();
        if (workspace.State != WorkspaceState.Connecting || disconnecting || updating ||
            credentialFallbackAttempted || interactiveLogonPending || connection is not { } attempt)
            return;
        connectionTimeout.Stop();
        credentialFallbackAttempted = interactiveLogonPending = true;
        if (!Visible)
            ShowConsole();
        if (!startWithPrompt)
            Log("检测到子会话停留在 Windows 登录界面（常见于 Win11 指纹/PIN 登录），正在请求系统凭据验证...");
        UpdateUi();

        try
        {
            using var cred = WindowsCredentialPrompt.Prompt(Handle, "MiroWorld — 验证当前用户凭据",
                "当前会话使用指纹/PIN 登录，需要验证一次 Windows 账户密码以启动镜像工作区（密码仅用于本次连接，不会被保存）。",
                $"{Environment.UserDomainName}\\{Environment.UserName}");
            // CredUI pumps messages; a disconnect, shutdown or late logon may have finished this attempt.
            if (connection != attempt || disconnecting || updating || workspace.State != WorkspaceState.Connecting)
                return;

            if (cred is not null)
            {
                Log("已获取临时凭据，正在重新连接子会话...");
                // Replace only the client viewport; leave the Windows session intact.
                var stalled = view;
                view = null; // Ignore disconnect callbacks from the discarded ActiveX control.
                if (stalled is not null)
                {
                    try { stalled.Disconnect(); }
                    catch (Exception ex) when (IsOperational(ex)) { Log("Could not disconnect the previous RDP view cleanly."); }
                    finally { stalled.Dispose(); }
                }
                connectionTimeout.Interval = ChildLogonTimeout;
                ConnectView(reconnecting: false, credential: cred);
            }
            else
            {
                connectionTimeout.Interval = ManualLogonTimeout;
                if (startWithPrompt)
                    ConnectView(reconnecting: false);
                if (connection != attempt || disconnecting || workspace.State != WorkspaceState.Connecting)
                    return;
                view?.SetInteractive(true);
                connectionTimeout.Start();
                Log("已取消凭据弹窗：您可直接点击下方子会话画面手动输入密码登录，完成后将自动切换为只读并启动 Agent。");
            }
        }
        catch (Exception ex) when (IsOperational(ex))
        {
            Fault($"RDP logon fallback failed (0x{ex.HResult:X8}).");
        }
        UpdateUi();
    }

    private void DisconnectSession()
    {
        logonStallTimer.Stop();
        connectionTimeout.Interval = ChildLogonTimeout;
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
        connectionTimeout.Interval = ChildLogonTimeout;
        logonStallTimer.Stop();
        interactiveLogonPending = false;
        view?.ClearEphemeralCredentials();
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
        credentialConnect.Enabled = connect.Enabled;
        reconnect.Enabled = canChangeSession && enabled == true && !disconnecting && (workspace.State == WorkspaceState.Connecting || connected ||
            ((workspace.State is WorkspaceState.Disconnected or WorkspaceState.Faulted) && !busy));
        resetChild.Enabled = canChangeSession && enabled == true && childSession is > 0 && childSession != parentSession && !busy && !disconnecting;
        mode.Enabled = connected;
        mode.Text = workspace.State == WorkspaceState.ConnectedInteractive ? "Mode: Take Over / Release" : "Mode: Read-Only / Take Over";
        handshake.Enabled = connected && !busy;
        heartbeat.Enabled = notepad.Enabled = shutdown.Enabled = connected && agent is not null && !busy;
        copyCommand.Enabled = connected && !busy;
        (childStatus.Text, childStatus.DotColor) = (connected, agent is not null, workspace.State, enabled) switch
        {
            (true, true, _, _) => ($"工作区在线 · Session {childSession}", MaterialTheme.StatusOnline),
            (_, _, _, false) => ("子会话未启用", MaterialTheme.StatusError),
            (true, false, _, _) => ("工作区已连接 · Agent 未验证", MaterialTheme.StatusWarning),
            (_, _, WorkspaceState.Connecting, _) => ("正在连接子会话...", MaterialTheme.StatusConnecting),
            (_, _, _, true) => ("工作区就绪 · 未连接", MaterialTheme.StatusWarning),
            _ => ("工作区状态未知", MaterialTheme.StatusOffline)
        };
        viewportEmptyState.Visible = view is null || !(workspace.IsConnected || workspace.State == WorkspaceState.Connecting);
        if (viewportEmptyState.Visible)
            viewportEmptyState.BringToFront();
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
            logonStallTimer.Dispose();
            lifetime.Dispose();
        }
        base.Dispose(disposing);
        if (releaseUiResources)
        {
            applicationIcon?.Dispose();
            brandImage?.Dispose();
            consoleFont.Dispose();
            brandFont.Dispose();
            subtitleFont.Dispose();
            diagnosticsFont.Dispose();
            logHeaderFont.Dispose();
            logFont.Dispose();
        }
    }
}
