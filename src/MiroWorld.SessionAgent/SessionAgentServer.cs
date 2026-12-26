using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.SessionAgent;

public sealed class SessionAgentServer(string pipeName, int parentSessionId, ISessionValidator sessionValidator,
    Func<IReadOnlyList<WindowInfo>>? listWindows = null, IWindowFrameCapture? capture = null, IWindowInputInjector? inputInjector = null,
    IWindowIconProvider? iconProvider = null)
{
    private readonly HandshakeResult identity = new(Environment.ProcessId, WtsChildSessionService.CurrentSessionId,
        WtsChildSessionService.CurrentUser.Value, typeof(SessionAgentServer).Assembly.GetName().Version!.ToString());
    private readonly bool hasWindowOverride = listWindows is not null;
    private readonly Func<IReadOnlyList<WindowInfo>> enumerate = listWindows ?? (() => new WindowEnumerator().ListWindows());
    private readonly IWindowInputInjector injector = inputInjector ?? new ChildWindowInputInjector(parentSessionId);
    private readonly IWindowIconProvider windowIcons = iconProvider ?? new WindowIconProvider();
    private byte[] screenshotScratch = [];
    private readonly OwnershipCoordinator ownership = new();
    private readonly ConcurrentDictionary<long, ProjectionSession> projections = new();
    // Owned by the serial RPC loop, including its disconnect callback.
    private readonly Dictionary<(long Hwnd, int Pid), AgentHeldButtons> agentHeldButtons = new();

    private sealed class AgentHeldButtons(WindowInfo window)
    {
        public WindowInfo Window { get; set; } = window;
        public (int? X, int? Y, double? NormX, double? NormY) Point { get; set; }
        public HashSet<MouseButtonKind> Buttons { get; } = [];
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await new NamedPipeRpcServer(pipeName, parentSessionId, sessionValidator)
                .RunAsync(Dispatch, cancellationToken, ReleaseAll).ConfigureAwait(false);
        }
        finally
        {
            ReleaseAll();
        }
    }

    private RpcResponse Dispatch(RpcRequest request) => request.Action switch
    {
        RpcAction.Handshake => RpcResponse.Ok(request.Id, identity),
        RpcAction.Heartbeat => RpcResponse.Ok(request.Id, new HeartbeatResult(DateTimeOffset.UtcNow, identity.SessionId)),
        RpcAction.LaunchApp => Launch(request),
        RpcAction.LaunchTarget => LaunchTarget(request),
        RpcAction.ListWindows => RpcResponse.Ok(request.Id, new ListWindowsResult(EnumerateAndReconcile(), projections.Keys.ToArray())),
        RpcAction.StartProjection => StartProjection(request),
        RpcAction.StopProjection => request.Hwnd is > 0 and var hwnd
            ? RpcResponse.Ok(request.Id, new StopProjectionResult(hwnd, StopProjection(hwnd)))
            : RpcResponse.Reject(request.Id, "A positive HWND is required."),
        RpcAction.SetWindowOwner => SetWindowOwner(request),
        RpcAction.SetInputOwner => SetInputOwner(request),
        RpcAction.SendWindowInput => SendWindowInput(request),
        RpcAction.ResizeWindow => ResizeWindow(request),
        RpcAction.CaptureWindowPng => CaptureWindowPng(request),
        RpcAction.GetWindowIcon => GetWindowIcon(request),
        RpcAction.Shutdown => Shutdown(request),
        _ => RpcResponse.Reject(request.Id, "Unknown RPC action.")
    };

    private IReadOnlyList<WindowInfo> EnumerateAndReconcile() => ReconcileLiveWindows().Select(window =>
        window with { Owner = ownership.EnsureWindowLease(window.Hwnd, window.Pid, OwnerRole.Agent).Owner }).ToArray();

    private IReadOnlyList<WindowInfo> ReconcileLiveWindows()
    {
        var windows = enumerate();
        var live = new Dictionary<long, int>(windows.Count);
        foreach (var window in windows)
            live[window.Hwnd] = window.Pid;
        // Missing from the visible enumeration does not mean the HWND was destroyed.
        ownership.ReconcileLiveWindows(live, (hwnd, pid) => WindowEnumerator.IsWindowAlive((nint)hwnd, pid));
        foreach (var key in agentHeldButtons.Keys.ToArray())
        {
            if (live.TryGetValue(key.Hwnd, out var pid) ? pid != key.Pid : !WindowEnumerator.IsWindowAlive((nint)key.Hwnd, key.Pid))
                agentHeldButtons.Remove(key);
        }
        foreach (var (hwnd, projection) in projections)
        {
            if ((!live.TryGetValue(hwnd, out var pid) || pid != projection.Window.Pid) &&
                !WindowEnumerator.IsWindowAlive((nint)hwnd, projection.Window.Pid))
                StopProjection(hwnd);
        }
        return windows;
    }

    // Looking up an action target must not register a new or reused HWND.
    private WindowInfo? FindWindow(RpcRequest request) => request.Hwnd is > 0 and var hwnd
        ? ReconcileLiveWindows().FirstOrDefault(window => window.Hwnd == hwnd && (request.TargetPid is null || request.TargetPid == window.Pid))
        : null;

    private WindowInfo? FindInputWindow(RpcRequest request)
    {
        if (request.Hwnd is > 0 and var hwnd && request.TargetPid is > 0 and var targetPid &&
            projections.TryGetValue(hwnd, out var projection))
        {
            if (projection.Window.Pid != targetPid) return null;
            if (!hasWindowOverride)
                return WindowEnumerator.IsWindowVisibleWithBounds((nint)hwnd, targetPid) ? projection.Window : null;
        }
        return FindWindow(request);
    }

    // The pipe dispatch loop is serial: no lease transition can interleave with the native call.
    private RpcResponse SendWindowInput(RpcRequest request)
    {
        if (FindInputWindow(request) is not { } window)
            return WindowNotFound(request);
        if (request.Input is not { } input || !input.IsValid())
            return RpcResponse.Reject(request.Id, "INVALID: A valid input event is required.");
        if (!ownership.CanExecuteInput(window.Hwnd, window.Pid, input.Actor, out var reason))
            return RpcResponse.Reject(request.Id, "CONFLICT: " + reason);
        if (!injector.TrySendInput(window, input, out var error))
            return RpcResponse.Reject(request.Id, "REJECTED: " + error);
        if (input.Actor == OwnerRole.Agent)
            TrackAgentButtons(window, input);
        return RpcResponse.Ok(request.Id, new SendWindowInputResult(window.Hwnd, true));
    }

    private void TrackAgentButtons(WindowInfo window, WindowInputEvent input)
    {
        var key = (window.Hwnd, window.Pid);
        agentHeldButtons.TryGetValue(key, out var held);
        switch (input.Kind)
        {
            case InputEventKind.MouseDown when input.Button is { } down:
                if (held is null)
                    agentHeldButtons.Add(key, held = new AgentHeldButtons(window));
                held.Buttons.Add(down);
                break;
            case InputEventKind.MouseUp when input.Button is { } up:
                if (held is not null && held.Buttons.Remove(up) && held.Buttons.Count == 0)
                    agentHeldButtons.Remove(key);
                return;
            case InputEventKind.MouseMove when held is not null:
                break;
            default:
                return;
        }
        held.Window = window;
        held.Point = (input.X, input.Y, input.NormX, input.NormY);
    }

    private void ReleaseAgentHeldButtons(long? onlyHwnd = null)
    {
        foreach (var key in agentHeldButtons.Keys.Where(key => onlyHwnd is null || key.Hwnd == onlyHwnd).ToArray())
        {
            if (!agentHeldButtons.Remove(key, out var held))
                continue;
            var (x, y, normX, normY) = held.Point;
            foreach (var button in held.Buttons)
            {
                // Internal cleanup only: RPC input still goes through the ownership check.
                try { injector.TrySendInput(held.Window, new(InputEventKind.MouseUp, OwnerRole.Human, normX, normY, x, y, button), out _); }
                catch (Exception) { } // A failed release must not interrupt takeover or other releases.
            }
        }
    }

    private RpcResponse ResizeWindow(RpcRequest request)
    {
        if (FindWindow(request) is not { } window)
            return WindowNotFound(request);
        if (!ownership.CanExecuteInput(window.Hwnd, window.Pid, OwnerRole.Human, out var reason))
            return RpcResponse.Reject(request.Id, "CONFLICT: " + reason);
        if (request.Width is not (>= 160 and <= 3840) || request.Height is not (>= 120 and <= 2160))
            return RpcResponse.Reject(request.Id, "INVALID: Size must be within 160..3840 by 120..2160.");
        var width = request.Width.Value;
        var height = request.Height.Value;
        return injector.TryResizeWindow(window, width, height, out var error)
            ? RpcResponse.Ok(request.Id, new ResizeWindowResult(window.Hwnd, width, height))
            : RpcResponse.Reject(request.Id, "REJECTED: " + error);
    }

    private RpcResponse GetWindowIcon(RpcRequest request)
    {
        if (FindWindow(request) is not { } window)
            return WindowNotFound(request);
        var png = windowIcons.GetIconPng(window);
        return RpcResponse.Ok(request.Id, new GetWindowIconResult(window.Hwnd,
            png is null ? null : Convert.ToBase64String(png)));
    }

    private RpcResponse CaptureWindowPng(RpcRequest request)
    {
        if (FindWindow(request) is not { } window)
            return WindowNotFound(request);
        if (request.Actor == OwnerRole.Agent && !ownership.CanExecuteInput(window.Hwnd, window.Pid, OwnerRole.Agent, out var reason))
            return RpcResponse.Reject(request.Id, "CONFLICT: " + reason);
        try
        {
            // Keep the native DCs on the thread handling this request.
            using var requestCapture = capture is null ? new PrintWindowFrameCapture() : null;
            if (!(capture ?? requestCapture!).TryCapture(window, SharedMemoryFrameChannel.MaxCapacityBytes, ref screenshotScratch, out var frame))
                return RpcResponse.Reject(request.Id, "REJECTED: Could not capture the target window.");
            var png = WindowFramePng.Encode(frame, screenshotScratch);
            return RpcResponse.Ok(request.Id, new CaptureWindowPngResult(window.Hwnd, frame.Width, frame.Height, png,
                frame.AnchorOffsetX, frame.AnchorOffsetY, frame.Width > window.Width || frame.Height > window.Height));
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            return RpcResponse.Reject(request.Id, "REJECTED: Could not encode the target window as PNG.");
        }
    }

    private static RpcResponse WindowNotFound(RpcRequest request)
    {
        if (request.Hwnd is not (> 0 and var hwnd))
            return RpcResponse.Reject(request.Id, "INVALID: A positive HWND is required.");
        if (hwnd > uint.MaxValue)
            return RpcResponse.Reject(request.Id, "NOT_FOUND: HWND is outside the supported range.");
        var expectedPid = request.TargetPid ?? WindowEnumerator.GetWindowProcessId((nint)hwnd);
        return RpcResponse.Reject(request.Id, WindowEnumerator.IsWindowAlive((nint)hwnd, expectedPid)
            ? "WINDOW_HIDDEN: Target window is temporarily unavailable (hidden or minimized)."
            : "WINDOW_GONE: Target window has closed or changed process.");
    }

    private RpcResponse StartProjection(RpcRequest request)
    {
        var window = FindWindow(request);
        if (window is null)
            return WindowNotFound(request);
        if (projections.TryGetValue(window.Hwnd, out var existing))
        {
            if (existing.Window.Pid == window.Pid)
                return RpcResponse.Ok(request.Id, existing.Result);
            StopProjection(window.Hwnd);
        }
        var limit = SharedMemoryFrameChannel.MaxCapacityBytes;
        if (window.Width <= 0 || window.Height <= 0 || window.Width > limit / 4 / window.Height)
            return RpcResponse.Reject(request.Id, "Window exceeds frame capacity.");
        // Reserve headroom for both resizes and popup bounds outside the original window.
        try
        {
            var projection = new ProjectionSession(window, SharedMemoryFrameChannel.CreateWriter(limit), capture);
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
        var key = (hwnd, projection.Window.Pid);
        if (agentHeldButtons.ContainsKey(key) &&
            !WindowEnumerator.IsWindowAlive((nint)hwnd, key.Pid) &&
            (!hasWindowOverride || !enumerate().Any(window => window.Hwnd == hwnd && window.Pid == key.Pid)))
            agentHeldButtons.Remove(key);
        return true;
    }

    private RpcResponse SetWindowOwner(RpcRequest request)
    {
        if (FindWindow(request) is not { } window)
            return WindowNotFound(request);
        if (request.Owner is not { } owner || !Enum.IsDefined(owner))
            return RpcResponse.Reject(request.Id, "A visible HWND and valid owner are required.");
        var result = ownership.SetWindowOwner(window.Hwnd, window.Pid, owner);
        if (owner == OwnerRole.Human)
        {
            ReleaseAgentHeldButtons(window.Hwnd);
            if (!injector.TryActivateWindow(window, out var error))
                Trace.TraceWarning("Could not activate Human-owned window 0x{0:X}: {1}", window.Hwnd, error);
        }
        return RpcResponse.Ok(request.Id, result);
    }

    private RpcResponse SetInputOwner(RpcRequest request)
    {
        if (request.Owner is not { } owner || !Enum.IsDefined(owner))
            return RpcResponse.Reject(request.Id, "A valid input owner is required.");
        var result = ownership.SetInputOwner(owner);
        if (owner == OwnerRole.Human)
            ReleaseAgentHeldButtons();
        return RpcResponse.Ok(request.Id, result);
    }

    private RpcResponse Shutdown(RpcRequest request)
    {
        ReleaseAll();
        return RpcResponse.Ok(request.Id, new ShutdownResult(true));
    }

    private void ReleaseAll()
    {
        ReleaseAgentHeldButtons();
        foreach (var hwnd in projections.Keys)
            StopProjection(hwnd);
        ownership.ReleaseAllOnDisconnect();
    }

    internal static bool TryValidateLaunchTarget(string? path, out string normalizedPath, out string error)
    {
        normalizedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl))
        {
            error = "A valid file path is required.";
            return false;
        }
        // Require a Windows drive or UNC path, not a shell or URI scheme.
        if (!Path.IsPathFullyQualified(path) || path.IndexOf("://", StringComparison.Ordinal) >= 0)
        {
            error = "A fully qualified Windows file path is required.";
            return false;
        }
        if (!File.Exists(path))
        {
            error = "Target file does not exist or is inaccessible.";
            return false;
        }
        normalizedPath = Path.GetFullPath(path);
        error = string.Empty;
        return true;
    }

    private RpcResponse LaunchTarget(RpcRequest request)
    {
        if (!TryValidateLaunchTarget(request.TargetPath, out var launchPath, out var error))
            return RpcResponse.Reject(request.Id, error);
        try
        {
            var arguments = request.TargetArguments;
            var workingDirectory = request.WorkingDirectory;
            if (ShellLinkResolver.TryResolve(launchPath, out var link) &&
                TryValidateLaunchTarget(link.TargetPath, out var resolvedTarget, out _))
            {
                launchPath = resolvedTarget;
                if (string.IsNullOrEmpty(arguments))
                    arguments = link.Arguments;
                if (string.IsNullOrEmpty(workingDirectory))
                    workingDirectory = link.WorkingDirectory;
            }

            var profilesRootDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MiroWorld", "AgentProfiles");
            var (launchArguments, usedIsolatedProfile) = ApplyCrossSessionProfileIsolation(
                launchPath, arguments, profilesRootDir, IsRunningInOtherSession);
            if (usedIsolatedProfile)
                Directory.CreateDirectory(GetIsolatedProfileDirectory(profilesRootDir, Path.GetFileNameWithoutExtension(launchPath)));

            var start = new ProcessStartInfo(launchPath)
            {
                UseShellExecute = !usedIsolatedProfile,
                Arguments = launchArguments,
                WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory :
                    Path.GetDirectoryName(launchPath) ?? Environment.SystemDirectory
            };
            using var process = Process.Start(start);
            return RpcResponse.Ok(request.Id, new LaunchTargetResult(process?.Id, launchPath, usedIsolatedProfile));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return RpcResponse.Reject(request.Id, $"Target did not open: {ex.Message}");
        }
    }

    internal static (string Arguments, bool UsedIsolatedProfile) ApplyCrossSessionProfileIsolation(
        string executablePath, string? existingArguments, string profilesRootDir, Func<string, bool> isRunningInOtherSession)
    {
        var procName = Path.GetFileNameWithoutExtension(executablePath).ToLowerInvariant();
        if (executablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            procName is ("msedge" or "chrome" or "brave" or "vivaldi" or "opera" or "code") &&
            existingArguments?.Contains("--user-data-dir", StringComparison.OrdinalIgnoreCase) != true &&
            isRunningInOtherSession(procName))
        {
            var profileDir = GetIsolatedProfileDirectory(profilesRootDir, procName);
            return ($"--user-data-dir=\"{profileDir}\" --no-first-run {existingArguments}".Trim(), true);
        }

        return (existingArguments ?? string.Empty, false);
    }

    private static string GetIsolatedProfileDirectory(string profilesRootDir, string procName) =>
        Path.Combine(profilesRootDir, procName.ToLowerInvariant());

    private bool IsRunningInOtherSession(string procName)
    {
        Process[] processes = [];
        try
        {
            processes = Process.GetProcessesByName(procName);
            foreach (var process in processes)
            {
                try
                {
                    if (process.SessionId != identity.SessionId)
                        return true;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    // A process may have exited since enumeration; keep checking the others.
                }
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
        return false;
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
