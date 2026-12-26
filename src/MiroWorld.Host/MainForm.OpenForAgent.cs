using System.IO;
using System.Security;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.Host;

internal sealed partial class MainForm
{
    private const string RegisterExplorerLabel = "注册右键菜单（为 Agent 打开）";
    private const string UnregisterExplorerLabel = "卸载右键菜单（为 Agent 打开）";
    private readonly Button contextMenuButton = new() { Text = RegisterExplorerLabel, AutoSize = true };
    private ToolStripMenuItem? contextMenuItem;
    private readonly SemaphoreSlim launchGate = new(1, 1);
    private bool launchInProgress;

    private void UpdateExplorerContextMenuLabel()
    {
        try
        {
            var label = ExplorerContextMenu.IsRegistered() ? UnregisterExplorerLabel : RegisterExplorerLabel;
            contextMenuButton.Text = label == RegisterExplorerLabel ? "注册右键菜单" : "卸载右键菜单";
            if (contextMenuItem is not null)
                contextMenuItem.Text = label;
        }
        catch (Exception ex) when (IsOperational(ex) || ex is SecurityException)
        {
            Log($"无法读取右键菜单状态：{ex.Message}");
        }
    }

    private void ToggleExplorerContextMenu()
    {
        try
        {
            var registered = ExplorerContextMenu.IsRegistered();
            if (registered)
                ExplorerContextMenu.Unregister();
            else
                ExplorerContextMenu.Register(Program.HostExePath);
            UpdateExplorerContextMenuLabel();
            ReportOpenStatus(registered ? "已卸载右键菜单" : "已注册右键菜单");
        }
        catch (Exception ex) when (IsOperational(ex) || ex is SecurityException)
        {
            ReportOpenStatus($"无法更新右键菜单：{ex.Message}", ToolTipIcon.Error);
        }
    }

    private void ReportOpenStatus(string message, ToolTipIcon icon = ToolTipIcon.Info)
    {
        if (IsDisposed || lifetime.IsCancellationRequested)
            return;
        Log(message);
        if (consoleBounds is not null)
            trayIcon?.ShowBalloonTip(3000, "MiroWorld", message, icon);
    }

    internal async Task OpenTargetForAgentAsync(string targetPath)
    {
        if (updating || IsDisposed || lifetime.IsCancellationRequested)
            return;
        var token = lifetime.Token;
        try
        {
            await launchGate.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                if (updating)
                    return;
                if (!File.Exists(targetPath))
                {
                    ReportOpenStatus($"找不到目标文件：{targetPath}", ToolTipIcon.Error);
                    return;
                }

                if (!wts.IsEnabled())
                {
                    const string prompt = "首次使用需要启用 Windows 子会话功能（需一次管理员授权），是否启用并继续？";
                    if (MessageBox.Show(prompt, "MiroWorld", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    {
                        ReportOpenStatus("已取消：未启用 Windows 子会话功能。", ToolTipIcon.Warning);
                        return;
                    }
                    token.ThrowIfCancellationRequested();
                    await wts.EnableChildSessionsWithUac();
                    token.ThrowIfCancellationRequested();
                    RefreshWts();
                    if (!wts.IsEnabled())
                        throw new InvalidOperationException("Windows 子会话功能仍未启用。");
                }

                if (updating)
                    return;
                launchInProgress = true;
                UpdateUi();
                using var overlay = new StartupOverlayForm();
                if (workspace.IsConnected && agentConnection is not null && !disconnecting)
                    overlay.UpdateStatus("正在打开目标应用...");
                overlay.Show();

                var rpc = await EnsureLaunchConnectionAsync(overlay, token);
                overlay.UpdateStatus("正在打开目标应用...");
                async Task<IReadOnlyList<WindowInfo>> ListWindowsAsync(CancellationToken ct) =>
                    (await SendAgentAsync(rpc, RpcRequest.Create(RpcAction.ListWindows), ct)).ReadResult<ListWindowsResult>().Windows;

                var beforeHwnds = (await ListWindowsAsync(token)).Select(window => window.Hwnd).ToHashSet();
                var launched = (await SendAgentAsync(rpc, RpcRequest.CreateLaunchTarget(targetPath), token)).ReadResult<LaunchTargetResult>();
                var filename = Path.GetFileName(launched.TargetPath);
                var isolationNote = launched.UsedIsolatedProfile ? "（主桌面已运行，已自动启用独立 Agent 配置文件）" : "";
                var openedStatus = $"已在 Agent 工作区打开 {filename}{isolationNote}";
                WindowInfo? matched = null;
                using (var poll = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    poll.CancelAfter(TimeSpan.FromSeconds(20));
                    using var interval = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                    try
                    {
                        do
                        {
                            matched = MatchLaunchedWindow(await ListWindowsAsync(poll.Token), beforeHwnds, launched.Pid);
                            if (matched is not null && !beforeHwnds.Contains(matched.Hwnd))
                                break;
                        } while (await interval.WaitForNextTickAsync(poll.Token));
                    }
                    catch (OperationCanceledException) when (poll.IsCancellationRequested && !token.IsCancellationRequested) { }
                }

                token.ThrowIfCancellationRequested();
                if (matched is null)
                {
                    ReportOpenStatus($"{openedStatus}，但未找到可投影的窗口。", ToolTipIcon.Warning);
                    return;
                }
                if (agentConnection != rpc)
                    throw new InvalidOperationException("Agent 连接已断开。");
                await OpenProjectionAsync(matched);
                if (projections.ContainsKey(matched.Hwnd))
                    ReportOpenStatus(openedStatus);
                else
                    ReportOpenStatus($"{openedStatus}，但窗口已不可用。", ToolTipIcon.Warning);
            }
            finally
            {
                launchInProgress = false;
                launchGate.Release();
                if (!IsDisposed && !Disposing)
                    UpdateUi();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (OperationCanceledException) { ReportOpenStatus("Agent 工作区请求已取消或超时。", ToolTipIcon.Error); }
        catch (Exception ex) when (IsOperational(ex) || ex is TimeoutException)
        {
            ReportOpenStatus($"无法为 Agent 打开文件：{ex.Message}", ToolTipIcon.Error);
        }
    }

    private Task<NamedPipeRpcConnection> EnsureLaunchConnectionAsync(StartupOverlayForm overlay, CancellationToken token) =>
        ConnectWithAutoResetAsync<NamedPipeRpcConnection>(
            ct => TryLaunchConnectionAsync(overlay, ct),
            async ct =>
            {
                if (updating)
                    throw new InvalidOperationException("MiroWorld 正在更新，无法重置工作区。");
                await ResetChildSessionAsync(ct);
            },
            message =>
            {
                overlay.UpdateStatus(message);
                Log(message);
            }, token);

    private async Task<NamedPipeRpcConnection?> TryLaunchConnectionAsync(StartupOverlayForm overlay, CancellationToken token)
    {
        if (updating)
            throw new InvalidOperationException("MiroWorld 正在更新，无法连接工作区。");
        if (workspace.IsConnected && !disconnecting && agentConnection is { } verified)
            return verified;

        overlay.UpdateStatus("正在启动 Agent 工作区...");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        if (!workspace.IsConnected && workspace.State != WorkspaceState.Connecting)
            ConnectSession(reconnecting: false);
        while (workspace.State == WorkspaceState.Connecting)
            await Task.Delay(100, deadline.Token);
        if (!workspace.IsConnected || disconnecting)
            throw new InvalidOperationException("无法连接 Windows 子会话。");

        overlay.UpdateStatus("正在连接 Agent...");
        if (agentConnection is null && autoHandshake is { IsCompleted: false } pending)
            await pending.WaitAsync(deadline.Token);
        if (agentConnection is null && workspace.IsConnected && !disconnecting)
            await HandshakeAsync(deadline.Token);
        return workspace.IsConnected && !disconnecting ? agentConnection : null;
    }

    internal static async Task<T> ConnectWithAutoResetAsync<T>(Func<CancellationToken, Task<T?>> tryConnect,
        Func<CancellationToken, Task> resetChildSession, Action<string> reportStatus, CancellationToken token) where T : class
    {
        Exception? lastFailure = null;
        if (await AttemptAsync() is { } first)
            return first;

        token.ThrowIfCancellationRequested();
        reportStatus("首次连接 Agent 未成功，正在自动重开子会话...");
        await resetChildSession(token);
        await Task.Delay(800, token);

        return await AttemptAsync() ?? throw new InvalidOperationException(
            "自动重置工作区后仍无法连接 Agent。请检查工作区状态后重试。", lastFailure);

        async Task<T?> AttemptAsync()
        {
            token.ThrowIfCancellationRequested();
            lastFailure = null;
            try
            {
                var result = await tryConnect(token);
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                (IsOperational(ex) || ex is TimeoutException or OperationCanceledException))
            {
                lastFailure = ex;
                return null;
            }
        }
    }

    internal static WindowInfo? MatchLaunchedWindow(IReadOnlyList<WindowInfo> currentWindows,
        IReadOnlySet<long> beforeHwnds, int? launchedPid)
    {
        WindowInfo? firstNew = null;
        WindowInfo? existingWithPid = null;
        foreach (var window in currentWindows)
        {
            if (!beforeHwnds.Contains(window.Hwnd))
            {
                if (window.Pid == launchedPid)
                    return window;
                firstNew ??= window;
            }
            else if (window.Pid == launchedPid)
                existingWithPid ??= window;
        }
        return firstNew ?? existingWithPid;
    }
}
