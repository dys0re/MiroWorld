using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Xml.Serialization;

namespace MiroWorld.Windows;

public sealed class EphemeralRdpCredential(string domain, string userName, string password) : IDisposable
{
    [JsonIgnore, IgnoreDataMember, XmlIgnore]
    public string Domain { get; private set; } = domain;

    [JsonIgnore, IgnoreDataMember, XmlIgnore]
    public string UserName { get; private set; } = userName;

    [JsonIgnore, IgnoreDataMember, XmlIgnore]
    public string Password { get; private set; } = password;

    public override string ToString() => "[Redacted]";

    // Managed strings are immutable; release our references rather than attempting to overwrite them.
    public void Dispose() => Domain = UserName = Password = string.Empty;
}

public static class WindowsCredentialPrompt
{
    private const uint CredUiWinGeneric = 0x1; // No CREDUIWIN_CHECKBOX: never offer to save.
    private const uint CredPackGenericCredentials = 0x4;
    private const uint UnpackFlags = 0; // Do not request protected credentials.
    private const int ErrorInsufficientBuffer = 122;

    public static unsafe EphemeralRdpCredential? Prompt(nint ownerHwnd, string caption, string message,
        string? defaultUserName = null)
    {
        var info = new CredUiInfo
        {
            Size = Marshal.SizeOf<CredUiInfo>(),
            Owner = ownerHwnd,
            Caption = caption,
            Message = message,
            Banner = 0
        };
        byte[]? input = null;
        nint output = 0;
        uint outputSize = 0;
        try
        {
            uint inputSize = 0;
            if (!string.IsNullOrEmpty(defaultUserName) &&
                !CredPackAuthenticationBufferW(CredPackGenericCredentials, defaultUserName, string.Empty, null, ref inputSize) &&
                Marshal.GetLastWin32Error() == ErrorInsufficientBuffer && inputSize > 0)
            {
                input = new byte[inputSize];
            }

            uint authPackage = 0;
            var save = false;
            uint result;
            fixed (byte* packed = input)
            {
                var hasInput = packed != null && CredPackAuthenticationBufferW(CredPackGenericCredentials,
                    defaultUserName!, string.Empty, packed, ref inputSize);
                result = CredUIPromptForWindowsCredentialsW(ref info, 0, ref authPackage,
                    hasInput ? (nint)packed : 0, hasInput ? inputSize : 0, out output, out outputSize, ref save,
                    CredUiWinGeneric);
            }
            // ERROR_CANCELLED (1223) and other prompt errors both select the viewport fallback.
            return result == 0 && output != 0 && outputSize != 0 ? Unpack(output, outputSize) : null;
        }
        finally
        {
            if (input is not null)
                CryptographicOperations.ZeroMemory(input);
            if (output != 0)
            {
                try { CryptographicOperations.ZeroMemory(new Span<byte>((void*)output, checked((int)outputSize))); }
                finally { Marshal.FreeCoTaskMem(output); }
            }
        }
    }

    public static bool TrySplitUserName(string rawUserName, out string domain, out string userName)
    {
        domain = userName = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUserName))
            return false;
        var separator = rawUserName.IndexOf('\\');
        if (separator < 0)
        {
            userName = rawUserName;
            return true;
        }
        if (separator == 0 || separator == rawUserName.Length - 1 || rawUserName.IndexOf('\\', separator + 1) >= 0)
            return false;
        domain = rawUserName[..separator];
        userName = rawUserName[(separator + 1)..];
        return true;
    }

    private static unsafe EphemeralRdpCredential? Unpack(nint output, uint outputSize)
    {
        uint userSize = 0, domainSize = 0, passwordSize = 0;
        if (CredUnPackAuthenticationBufferW(UnpackFlags, output, outputSize,
                null, ref userSize, null, ref domainSize, null, ref passwordSize) ||
            Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || userSize == 0)
            return null;

        char[] user = new char[userSize], domain = new char[Math.Max(1u, domainSize)],
            password = new char[Math.Max(1u, passwordSize)];
        domainSize = (uint)domain.Length;
        passwordSize = (uint)password.Length;
        fixed (char* userPtr = user, domainPtr = domain, passwordPtr = password)
        {
            try
            {
                if (!CredUnPackAuthenticationBufferW(UnpackFlags, output, outputSize,
                        userPtr, ref userSize, domainPtr, ref domainSize, passwordPtr, ref passwordSize))
                    return null;
                if (!TrySplitUserName(ReadString(user), out var parsedDomain, out var userName))
                    return null;
                if (parsedDomain.Length == 0)
                    parsedDomain = ReadString(domain);
                return new EphemeralRdpCredential(parsedDomain, userName, ReadString(password));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(user.AsSpan()));
                CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(domain.AsSpan()));
                CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(password.AsSpan()));
            }
        }
    }

    private static string ReadString(char[] buffer)
    {
        var end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end < 0 ? buffer.Length : end);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CredUiInfo
    {
        public int Size;
        public nint Owner;
        public string Message;
        public string Caption;
        public nint Banner;
    }

    [DllImport("credui.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CredUIPromptForWindowsCredentialsW(ref CredUiInfo info, uint authError,
        ref uint authPackage, nint input, uint inputSize, out nint output, out uint outputSize,
        [MarshalAs(UnmanagedType.Bool)] ref bool save, uint flags);

    [DllImport("credui.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool CredPackAuthenticationBufferW(uint flags, string user, string password,
        byte* buffer, ref uint size);

    [DllImport("credui.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool CredUnPackAuthenticationBufferW(uint flags, nint buffer, uint size,
        char* user, ref uint userSize, char* domain, ref uint domainSize, char* password, ref uint passwordSize);
}
