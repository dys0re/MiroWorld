using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.SessionAgent;

public sealed class SessionAgentServer(string pipeName, int parentSessionId, ISessionValidator sessionValidator,
    Func<IReadOnlyList<WindowInfo>>? listWindows = null, IWindowFrameCapture? capture = null)
{
    private readonly HandshakeResult identity = new(Environment.ProcessId, WtsChildSessionService.CurrentSessionId,
        WtsChildSessionService.CurrentUser.Value, typeof(SessionAgentServer).Assembly.GetName().Version!.ToString());
    private readonly Func<IReadOnlyList<WindowInfo>> enumerate = listWindows ?? (() => new WindowEnumerator().ListWindows());
    private readonly IWindowFrameCapture frameCapture = capture ?? new PrintWindowFrameCapture();
    private readonly OwnershipCoordinator ownership = new();
    private readonly ConcurrentDictionary<long, ProjectionSession> projections = new();

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await new NamedPipeRpcServer(pipeName, parentSessionId, sessionValidator)
                .RunAsync(Dispatch, cancellationToken, ReleaseAll).ConfigureAwait(false);
        }
        finally { ReleaseAll(); }
    }

    private RpcResponse Dispatch(RpcRequest request) => request.Action switch
    {
        RpcAction.Handshake => RpcResponse.Ok(request.Id, identity),
        RpcAction.Heartbeat => RpcResponse.Ok(request.Id, new HeartbeatResult(DateTimeOffset.UtcNow, identity.SessionId)),
        RpcAction.LaunchApp => Launch(request),
        RpcAction.ListWindows => RpcResponse.Ok(request.Id, new ListWindowsResult(EnumerateAndReconcile().Select(window =>
            window with { Owner = ownership.GetApplicationLease(window.Hwnd, window.Pid)?.Owner ?? OwnerRole.Agent }).ToArray())),
        RpcAction.StartProjection => StartProjection(request),
        RpcAction.StopProjection => request.Hwnd is > 0 and var hwnd
            ? RpcResponse.Ok(request.Id, new StopProjectionResult(hwnd, StopProjection(hwnd)))
            : RpcResponse.Reject(request.Id, "A positive HWND is required."),
        RpcAction.SetWindowOwner => SetWindowOwner(request),
        RpcAction.SetInputOwner => SetInputOwner(request),
        RpcAction.Shutdown => Shutdown(request),
        _ => RpcResponse.Reject(request.Id, "Unknown RPC action.")
    };

    private IReadOnlyList<WindowInfo> EnumerateAndReconcile()
    {
        var windows = enumerate();
        var live = new Dictionary<long, int>(windows.Count);
        foreach (var window in windows)
            live[window.Hwnd] = window.Pid;
        ownership.ReconcileLiveWindows(live);
        foreach (var (hwnd, projection) in projections)
        {
            if (!live.TryGetValue(hwnd, out var pid) || pid != projection.Window.Pid)
                StopProjection(hwnd);
        }
        return windows;
    }

    private WindowInfo? FindWindow(long? hwnd) => hwnd is > 0
        ? EnumerateAndReconcile().FirstOrDefault(window => window.Hwnd == hwnd)
        : null;

    private RpcResponse StartProjection(RpcRequest request)
    {
        var window = FindWindow(request.Hwnd);
        if (window is null)
            return RpcResponse.Reject(request.Id, "HWND is not a visible top-level window in this session.");
        if (projections.TryGetValue(window.Hwnd, out var existing))
        {
            if (existing.Window.Pid == window.Pid)
                return RpcResponse.Ok(request.Id, existing.Result);
            StopProjection(window.Hwnd);
        }
        var limit = SharedMemoryFrameChannel.MaxCapacityBytes;
        if (window.Width <= 0 || window.Height <= 0 || window.Width > limit / 4 / window.Height)
            return RpcResponse.Reject(request.Id, "Window exceeds frame capacity.");
        var bytes = Math.Max(32 * 1024 * 1024, window.Width * window.Height * 4); // Allow common resizes up to 4K UHD.
        try
        {
            var projection = new ProjectionSession(window, SharedMemoryFrameChannel.CreateWriter(bytes), frameCapture);
            projections[window.Hwnd] = projection; // Only the serial RPC loop mutates the table.
            return RpcResponse.Ok(request.Id, projection.Result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Trace.TraceError("Could not create frame channel: {0}", ex.Message);
            return RpcResponse.Reject(request.Id, "Could not create frame channel.");
        }
    }

    private bool StopProjection(long hwnd)
    {
        if (!projections.TryRemove(hwnd, out var projection))
            return false;
        projection.Dispose();
        return true;
    }

    private RpcResponse SetWindowOwner(RpcRequest request)
    {
        if (request.Owner is not { } owner || !Enum.IsDefined(owner) || FindWindow(request.Hwnd) is not { } window)
            return RpcResponse.Reject(request.Id, "A visible HWND and valid owner are required.");
        return RpcResponse.Ok(request.Id, ownership.SetWindowOwner(window.Hwnd, window.Pid, owner));
    }

    private RpcResponse SetInputOwner(RpcRequest request)
    {
        if (request.Owner is not { } owner || !Enum.IsDefined(owner))
            return RpcResponse.Reject(request.Id, "A valid input owner is required.");
        return RpcResponse.Ok(request.Id, ownership.SetInputOwner(owner));
    }

    private RpcResponse Shutdown(RpcRequest request)
    {
        ReleaseAll();
        return RpcResponse.Ok(request.Id, new ShutdownResult(true));
    }

    private void ReleaseAll()
    {
        foreach (var hwnd in projections.Keys)
            StopProjection(hwnd);
        ownership.ReleaseAllOnDisconnect();
    }

    private static RpcResponse Launch(RpcRequest request)
    {
        if (!AppAllowlist.TryResolve(request.AppKey, out var executable))
            return RpcResponse.Reject(request.Id, "Application is not allowlisted.");
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, executable))
            {
                UseShellExecute = false,
                WorkingDirectory = Environment.SystemDirectory
            });
            return process is null ? RpcResponse.Reject(request.Id, "Application did not start.")
                : RpcResponse.Ok(request.Id, new LaunchAppResult(process.Id));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return RpcResponse.Reject(request.Id, $"Application did not start: {ex.Message}");
        }
    }
}
