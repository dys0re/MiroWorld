using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace MiroWorld.Windows;

public enum ChildLogonState { Unknown, NotLoggedOn, LoggedOn }

public sealed class WtsChildSessionService
{
    public static int CurrentSessionId
    {
        get { using var process = Process.GetCurrentProcess(); return process.SessionId; }
    }

    public static SecurityIdentifier CurrentUser
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User ?? throw new InvalidOperationException("Current token has no user SID.");
        }
    }

    public bool IsEnabled()
    {
        if (!WTSIsChildSessionsEnabled(out var enabled))
            throw new Win32Exception();
        return enabled;
    }

    public int? GetChildSessionId()
    {
        if (!WTSGetChildSessionId(out var id))
        {
            const int ErrorNotFound = 1168;
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
                return null; // WTS has not created a child session yet.
            throw new Win32Exception(error);
        }
        return id is 0 or uint.MaxValue ? null : checked((int)id);
    }

    public bool IsChildSessionLoggedOn(int sessionId) => GetChildLogonState(sessionId) == ChildLogonState.LoggedOn;

    public ChildLogonState GetChildLogonState(int sessionId)
    {
        // -1 is WTS_CURRENT_SESSION, not a real session ID.
        if (sessionId < 0)
            return ChildLogonState.Unknown;
        const int WTSUserName = 5;
        nint buffer = 0;
        try
        {
            if (!WTSQuerySessionInformationW(0, sessionId, WTSUserName, out buffer, out var bytesReturned) ||
                buffer == 0 || bytesReturned < sizeof(char))
                return ChildLogonState.Unknown;

            return Marshal.ReadInt16(buffer) == 0 ? ChildLogonState.NotLoggedOn : ChildLogonState.LoggedOn;
        }
        finally
        {
            if (buffer != 0)
                WTSFreeMemory(buffer);
        }
    }

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(nint server, int sessionId, int infoClass,
        out nint buffer, out uint bytesReturned);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern void WTSFreeMemory(nint buffer);

    public async Task EnableChildSessionsWithUac()
    {
        if (IsEnabled())
            return;
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the host executable.");
        // The apphost is required: elevating dotnet.exe would not run our entry point.
        if (Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run MiroWorld.Host.exe to enable child sessions.");
        var start = new ProcessStartInfo(executable, "--enable-child-sessions")
        {
            UseShellExecute = true,
            Verb = "runas"
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the UAC helper.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new Win32Exception(process.ExitCode, $"Child Session enable failed (Win32 {process.ExitCode}).");
    }

    public static void EnableChildSessions()
    {
        if (!WTSEnableChildSessions(true))
            throw new Win32Exception();
    }

    public bool LogoffChildSession(int sessionId)
    {
        if (sessionId <= 0 || sessionId == CurrentSessionId)
            throw new ArgumentOutOfRangeException(nameof(sessionId), "Refusing to log off current or system session.");
        if (!WTSLogoffSession(IntPtr.Zero, sessionId, wait: true))
        {
            const int ErrorNotFound = 1168;
            const int ErrorCtxWinstationNotFound = 7022;
            var error = Marshal.GetLastWin32Error();
            if (error is ErrorNotFound or ErrorCtxWinstationNotFound)
                return false;
            throw new Win32Exception(error);
        }
        return true;
    }

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSLogoffSession(IntPtr server, int sessionId, [MarshalAs(UnmanagedType.Bool)] bool wait);

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSIsChildSessionsEnabled([MarshalAs(UnmanagedType.Bool)] out bool enabled);

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnableChildSessions([MarshalAs(UnmanagedType.Bool)] bool enable);

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSGetChildSessionId(out uint sessionId);
}
