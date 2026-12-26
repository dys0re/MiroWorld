using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MiroWorld.Windows;

public interface ISessionValidator
{
    bool IsAllowed(NamedPipeServerStream pipe, int expectedSessionId);
}

public sealed class NamedPipeSessionValidator : ISessionValidator
{
    public bool IsAllowed(NamedPipeServerStream pipe, int expectedSessionId) =>
        ChildSessionPipeSecurity.TryGetClientSessionId(pipe, out var actual) && actual == expectedSessionId;
}

public static class ChildSessionPipeSecurity
{
    private const uint PipeRejectRemoteClients = 0x8;
    private const uint FileFlagOverlapped = 0x40000000;
    // FILE_FLAG_FIRST_PIPE_INSTANCE shares the WRITE_OWNER bit (0x00080000).
    // Keep it in dwOpenMode so the server handle can correct the owner below.
    private const uint FileFlagFirstPipeInstance = 0x00080000;
    private const uint PipeAccessDuplex = 3;

    public static PipeSecurity CreateSecurity()
    {
        var sid = WtsChildSessionService.CurrentUser;
        var security = new PipeSecurity();
        security.SetOwner(sid);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    public static NamedPipeServerStream CreateServer(string name)
    {
        ValidateName(name);
        var descriptor = CreateSecurity().GetSecurityDescriptorBinaryForm();
        var pinned = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = pinned.AddrOfPinnedObject()
            };
            // Byte mode, overlapped I/O, one local instance, explicit current-user-only DACL.
            var handle = CreateNamedPipeW($@"\\.\pipe\{name}", PipeAccessDuplex | FileFlagOverlapped | FileFlagFirstPipeInstance,
                PipeRejectRemoteClients, 1, 16384, 16384, 0, ref attributes);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            NamedPipeServerStream server;
            try { server = new NamedPipeServerStream(PipeDirection.InOut, true, false, handle); }
            catch { handle.Dispose(); throw; }

            try
            {
                // An elevated token may default to Administrators, but CurrentUserOnly checks the user SID.
                var sid = WtsChildSessionService.CurrentUser;
                var currentOwner = server.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
                if (currentOwner != sid)
                {
                    var ownerSecurity = new PipeSecurity();
                    ownerSecurity.SetOwner(sid);
                    server.SetAccessControl(ownerSecurity);
                }
                return server;
            }
            catch { server.Dispose(); throw; }
        }
        finally { pinned.Free(); }
    }

    public static NamedPipeClientStream CreateClient(string name)
    {
        ValidateName(name);
        return new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, System.Security.Principal.TokenImpersonationLevel.Identification);
    }

    public static void ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length is < 1 or > 100 || name.Equals("anonymous", StringComparison.OrdinalIgnoreCase) ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("Invalid local pipe name.", nameof(name));
    }

    public static bool TryGetClientSessionId(NamedPipeServerStream pipe, out uint id) =>
        GetNamedPipeClientSessionId(pipe.SafePipeHandle, out id);

    public static (uint SessionId, uint ProcessId) GetServerIdentity(NamedPipeClientStream pipe)
    {
        if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var sessionId) ||
            !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid))
            throw new Win32Exception();
        return (sessionId, pid);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode,
        uint maxInstances, uint outBufferSize, uint inBufferSize, uint defaultTimeout, ref SecurityAttributes attributes);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint id);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint id);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint id);
}
