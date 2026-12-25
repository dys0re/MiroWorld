using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.SessionAgent;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        EnableDpiAwareness();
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

    private static void EnableDpiAwareness()
    {
        // Keep window bounds, hit tests and virtual-screen coordinates in the same DPI space.
        try
        {
            if (SetProcessDpiAwarenessContext((nint)(-4))) // PER_MONITOR_AWARE_V2
                return;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { }

        try
        {
            _ = SetProcessDPIAware();
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { }
    }

    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();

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

