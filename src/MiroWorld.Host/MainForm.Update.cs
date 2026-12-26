using MiroWorld.Core;
using MiroWorld.Windows;
using Velopack;

namespace MiroWorld.Host;

internal sealed partial class MainForm
{
    private readonly AppUpdater updater = new();
    private readonly System.Windows.Forms.Timer updateTimer = new() { Interval = 15_000 };
    private readonly Button checkUpdatesButton = new() { Text = "Check Updates", AutoSize = true };
    private readonly ToolStripMenuItem checkUpdatesMenuItem = new("检查更新");
    private bool checkingForUpdates;
    private bool updating;

    private void StartUpdateChecks()
    {
        checkUpdatesButton.Click += async (_, _) => await CheckForUpdatesAsync(manual: true);
        if (!updater.IsInstalled)
            return;

        updateTimer.Tick += async (_, _) =>
        {
            updateTimer.Interval = (int)TimeSpan.FromHours(6).TotalMilliseconds;
            await CheckForUpdatesAsync(manual: false);
        };
        updateTimer.Start();
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (checkingForUpdates || updating || IsDisposed || Disposing)
            return;
        if (!updater.IsInstalled)
        {
            if (manual)
                MessageBox.Show("当前为开发运行模式（未通过安装包安装），请使用安装包安装后启用自动更新。", "MiroWorld");
            return;
        }

        checkingForUpdates = true;
        checkUpdatesButton.Enabled = checkUpdatesMenuItem.Enabled = false;
        var token = lifetime.Token;
        try
        {
            var update = await Task.Run(() => updater.CheckAndDownloadAsync(token), token);
            token.ThrowIfCancellationRequested();
            if (update is null)
            {
                if (manual)
                    MessageBox.Show($"当前已是最新版本 (v{updater.CurrentVersion})。", "MiroWorld");
                return;
            }

            if (MessageBox.Show($"MiroWorld v{update.TargetFullRelease.Version} 已下载就绪。\n更新需要关闭 Agent 工作区并注销子会话，请先保存工作区内的文件。\n是否立即关闭工作区并更新？",
                "MiroWorld", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes
                && !token.IsCancellationRequested)
            {
                await PrepareForUpdateAndRestartAsync(update);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log($"Update: {ex.Message}");
            if (!token.IsCancellationRequested && (manual || updating))
                MessageBox.Show($"无法更新 MiroWorld：{ex.Message}", "MiroWorld", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            checkingForUpdates = false;
            if (!token.IsCancellationRequested)
            {
                if (updating)
                {
                    updating = false;
                    if (cua is null)
                        StartCua();
                    UpdateUi();
                }
                checkUpdatesButton.Enabled = checkUpdatesMenuItem.Enabled = true;
            }
        }
    }

    private async Task PrepareForUpdateAndRestartAsync(UpdateInfo update)
    {
        updating = true;
        UpdateUi();

        keepAlive.Stop();
        connectionTimeout.Stop();
        CloseWorkspaceWindows();
        cua?.Dispose();
        cua = null;
        copyCuaToken.Enabled = false;
        var clearedRunOnce = ClearOwnedRunOnce();

        // Detach the pipe so in-flight RPC continuations cannot reuse or reset it.
        var rpc = agentConnection;
        cuaCommands?.InvalidateAll();
        agentConnection = null;
        agent = null;
        connection?.Cancel();
        if (rpc is not null)
        {
            using (rpc)
            {
                try { await rpc.SendAsync(RpcRequest.Create(RpcAction.Shutdown), TimeSpan.FromSeconds(3)); }
                catch (Exception ex) when (IsOperational(ex) || ex is OperationCanceledException)
                {
                    Log($"Agent update shutdown: {ex.Message}");
                }
            }
        }

        if (IsDisposed || Disposing)
            return;
        ResetConnection();
        var rdp = view;
        view = null;
        try { rdp?.Disconnect(); }
        catch (Exception ex) when (IsOperational(ex)) { Log($"RDP update disconnect: {ex.Message}"); }
        finally { rdp?.Dispose(); }
        if (workspace.State != WorkspaceState.Disconnected)
            workspace.Disconnect();

        // A successful lookup with no child is safe; a timeout or failed logoff is not.
        var loggedOff = await Task.Run(() =>
        {
            var noChild = false;
            return TryLogoffChildSessionOnExit(parentSession, () =>
            {
                var id = wts.GetChildSessionId();
                Volatile.Write(ref noChild, id is null);
                return id;
            }, wts.LogoffChildSession, TimeSpan.FromSeconds(5)) || Volatile.Read(ref noChild);
        });

        if (IsDisposed || Disposing)
            return;
        if (loggedOff)
            childSession = null;
        if (!loggedOff || !clearedRunOnce)
            throw new InvalidOperationException("无法确认子会话已注销或启动项已清理。请稍后重试。");
        updater.ApplyAndRestart(update);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (updating && e.CloseReason == CloseReason.UserClosing)
            e.Cancel = true;
    }
}
