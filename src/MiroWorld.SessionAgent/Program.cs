using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.SessionAgent;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (!TryParse(args, out var pipeName, out var parentSession, out var excludedSession))
            return 2;
        var currentSession = WtsChildSessionService.CurrentSessionId;
        if (excludedSession == currentSession)
            return 0; // RunOnce may be consumed by a host-session logon.
        if (parentSession == currentSession)
            return 3; // Never act as the child agent from the host session.

        try
        {
            await new SessionAgentServer(pipeName, parentSession, new NamedPipeSessionValidator()).RunAsync();
            return 0;
        }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException or IOException or UnauthorizedAccessException)
        {
            Trace.TraceError("Session agent failed: {0}", ex.Message);
            return 1;
        }
    }

    private static bool TryParse(string[] args, out string pipe, out int parent, out int? excludedSession)
    {
        pipe = string.Empty;
        parent = -1;
        excludedSession = null;
        if (args.Length is not (4 or 6))
            return false;
        for (var i = 0; i < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--pipe" when pipe.Length == 0:
                    pipe = args[i + 1];
                    break;
                case "--parent-session" when parent == -1:
                    if (!int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out parent))
                        return false;
                    break;
                case "--only-if-not-session" when excludedSession is null:
                    if (!int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var session))
                        return false;
                    excludedSession = session;
                    break;
                default:
                    return false;
            }
        }
        return pipe.Length != 0 && parent >= 0;
    }
}

public sealed class SessionAgentServer(string pipeName, int parentSessionId, ISessionValidator sessionValidator)
{
    private readonly HandshakeResult identity = new(Environment.ProcessId, WtsChildSessionService.CurrentSessionId,
        WtsChildSessionService.CurrentUser.Value, typeof(SessionAgentServer).Assembly.GetName().Version!.ToString());

    public Task RunAsync(CancellationToken cancellationToken = default) =>
        new NamedPipeRpcServer(pipeName, parentSessionId, sessionValidator).RunAsync(Dispatch, cancellationToken);

    private RpcResponse Dispatch(RpcRequest request) => request.Action switch
    {
        RpcAction.Handshake => RpcResponse.Ok(request.Id, identity),
        RpcAction.Heartbeat => RpcResponse.Ok(request.Id, new HeartbeatResult(DateTimeOffset.UtcNow, identity.SessionId)),
        RpcAction.LaunchApp => Launch(request),
        RpcAction.Shutdown => RpcResponse.Ok(request.Id, new ShutdownResult(true)),
        _ => RpcResponse.Reject(request.Id, "Unknown RPC action.")
    };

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
