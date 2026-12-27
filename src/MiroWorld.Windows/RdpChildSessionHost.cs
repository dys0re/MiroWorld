using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MiroWorld.Windows;

public sealed class RdpChildSessionHost : AxHost
{
    private static readonly Guid[] Candidates =
    [
        new("A0C63C30-F08D-4AB4-907C-34905D770C7D"), // MsRdpClient10NotSafeForScripting
        new("8B918B82-7985-4C24-89DF-C33AD2BBFBCD"), // MsRdpClient9NotSafeForScripting
        new("A3BC03A0-041D-42E3-AD22-882B7865C9C5")  // MsRdpClient8NotSafeForScripting
    ];
    private static readonly Guid EventsInterface = new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
    private static readonly int[] DesktopScaleFactors = [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500];
    private readonly (int Id, Delegate Handler)[] sinks;
    private object? control;
    private IMsRdpExtendedSettings? extended;
    private bool connectRequested;
    private int attachedSinks;
    private string? initialProgram;
    private string? startupDirectory;
    private string? credentialDomain;
    private string? credentialUserName;
    private string? credentialPassword;
    private bool passwordApplied;

    public RdpChildSessionHost(Guid clsid) : base(clsid.ToString("B"))
    {
        ClassId = clsid;
        sinks =
        [
            (2, (Action)(() => Post(() =>
            {
                Diagnostic?.Invoke("RDP transport connected; waiting for child logon.");
                TransportConnected?.Invoke();
            }))),
            (3, (Action)(() => Post(() => LoginCompleted?.Invoke()))),
            (4, (Action<int>)(reason => Post(() =>
            {
                connectRequested = false;
                ClearEphemeralCredentials();
                SetInteractive(false);
                SessionDisconnected?.Invoke(reason);
            }))),
            (10, (Action<int>)(code => Post(() => FatalError?.Invoke(code)))),
            (11, (Action<int>)(code => Post(() => Diagnostic?.Invoke($"RDP warning: {code}.")))),
            (22, (Action<int>)(code => Post(() =>
            {
                Diagnostic?.Invoke($"RDP logon error: {code}.");
                LogonError?.Invoke(code);
            })))
        ];
        SetInteractive(false);
    }

    public Guid ClassId { get; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool EnableFrameBufferRedirection { get; set; } = false;
    public bool? FrameBufferRedirectionSupported { get; private set; }
    public bool IsInteractive { get; private set; }
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Control? FallbackFocusTarget { get; set; }
    public event Action? TransportConnected;
    public event Action? LoginCompleted;
    public event Action<int>? SessionDisconnected;
    public event Action<int>? FatalError;
    public event Action<int>? LogonError;
    public event Action<string>? Diagnostic;

    public static bool IsLogonFailureCode(int code) =>
        code is -1 or 0 or 1 or 2 or unchecked((int)0xC000006D) or unchecked((int)0xC000006E) or unchecked((int)0xC0000224);

    public static IEnumerable<Guid> ProbeRegisteredClasses() => Candidates.Where(clsid =>
    {
        using var registration = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid:B}\InprocServer32");
        return registration?.GetValue(null) is string;
    });

    // Called after EndInit on an already parented control, so a failed ActiveX activation can be discarded.
    public void EnsureAvailable()
    {
        _ = Handle;
        if (extended is null || attachedSinks != sinks.Length)
            throw new InvalidOperationException("RDP ActiveX extended settings or event sink is unavailable.");
    }

    protected override void AttachInterfaces()
    {
        control = GetOcx();
        extended = control as IMsRdpExtendedSettings;
    }

    protected override void CreateSink()
    {
        if (control is null)
            return;
        foreach (var (id, handler) in sinks)
        {
            ComEventsHelper.Combine(control, EventsInterface, id, handler);
            attachedSinks++;
        }
    }

    protected override void DetachSink()
    {
        ClearEphemeralCredentials();
        if (control is not null)
            while (attachedSinks > 0)
            {
                var (id, handler) = sinks[--attachedSinks];
                ComEventsHelper.Remove(control, EventsInterface, id, handler);
            }
        extended = null;
        control = null;
    }

    public void SetInitialProgram(string? command, string? workingDirectory)
    {
        if (connectRequested)
            throw new InvalidOperationException("Set the initial program before connecting.");
        initialProgram = command;
        startupDirectory = workingDirectory;
    }

    public void SetEphemeralCredentials(string? domain, string? userName, string? password)
    {
        if (connectRequested)
            throw new InvalidOperationException("Set ephemeral credentials before connecting.");
        credentialDomain = domain;
        credentialUserName = userName;
        credentialPassword = password;
    }

    public void ClearEphemeralCredentials()
    {
        credentialDomain = credentialUserName = credentialPassword = null;
        if (control is not null && passwordApplied)
        {
            // Some ActiveX versions reject changes while connected. Try again on disconnect.
            try
            {
                ((dynamic)control).AdvancedSettings8.ClearTextPassword = string.Empty;
                passwordApplied = false;
            }
            catch (Exception ex) when (IsCredentialPropertyError(ex)) { }
        }
    }

    private static bool IsCredentialPropertyError(Exception ex) => ex is COMException or ArgumentException
        or NotSupportedException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    public void Connect()
    {
        if (connectRequested)
            throw new InvalidOperationException("RDP is already connecting or connected.");
        try { ConnectCore(); }
        finally { ClearEphemeralCredentials(); }
    }

    private void ConnectCore()
    {
        EnsureAvailable();
        SetInteractive(false);
        FrameBufferRedirectionSupported = null;
        dynamic client = control!;
        client.Server = "localhost";
        // PerMonitorV2 already exposes screen bounds in physical pixels.
        var bounds = Screen.PrimaryScreen?.Bounds ?? Screen.FromControl(this).Bounds;
        var monitor = MonitorFromPoint(bounds.Location, 2); // MONITOR_DEFAULTTONEAREST
        var dpi = monitor != 0 && GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 ? (int)dpiX : DeviceDpi;
        var (desktopWidth, desktopHeight, desktopScaleFactor) = CalculateSessionDisplay(bounds.Size, dpi);
        client.DesktopWidth = desktopWidth;
        client.DesktopHeight = desktopHeight;
        TrySetDisplayProperty("DesktopScaleFactor", (uint)desktopScaleFactor);
        TrySetDisplayProperty("DeviceScaleFactor", 100u);
        client.ColorDepth = 32;
        dynamic advanced = client.AdvancedSettings8;
        advanced.EnableCredSspSupport = true;
        advanced.SmartSizing = true;
        advanced.EnableAutoReconnect = false; // Reconnection is an explicit ownership transition.
        advanced.RedirectClipboard = false;
        advanced.RedirectDrives = false;
        advanced.RedirectPrinters = false;
        advanced.RedirectPorts = false;
        advanced.RedirectSmartCards = false;
        advanced.RedirectDevices = false;
        advanced.RedirectPOSDevices = false;
        advanced.AudioCaptureRedirectionMode = false;
        dynamic secured = client.SecuredSettings2;
        secured.KeyboardHookMode = 0; // Keep Windows shortcut routing local.
        secured.AudioRedirectionMode = 2;

        object enabled = true;
        extended!.PutProperty("ConnectToChildSession", ref enabled); // Mandatory; never fall back to ordinary RDP.
        var fbEnabled = false;
        if (EnableFrameBufferRedirection)
        {
            try
            {
                enabled = true;
                extended.PutProperty("EnableFrameBufferRedirection", ref enabled);
                fbEnabled = true;
                FrameBufferRedirectionSupported = true;
            }
            catch (Exception ex) when (ex is COMException or ArgumentException or NotSupportedException)
            {
                FrameBufferRedirectionSupported = false;
                Diagnostic?.Invoke($"Frame-buffer redirection unavailable (0x{ex.HResult:X8}); continuing with embedded RDP.");
            }
        }

        var startupApplied = false;
        if (initialProgram is not null)
        {
            TrySetStartupProperty("WorkDir", () => secured.WorkDir = startupDirectory ?? string.Empty,
                "trying StartProgram without a custom working directory");
            TrySetStartupProperty("StartProgram", () =>
            {
                secured.StartProgram = initialProgram;
                startupApplied = true;
            }, "use the logon fallback or manual child startup");
        }
        if (!string.IsNullOrEmpty(credentialUserName))
            client.UserName = credentialUserName;
        if (!string.IsNullOrEmpty(credentialDomain))
            client.Domain = credentialDomain;
        if (!string.IsNullOrEmpty(credentialPassword))
        {
            passwordApplied = true;
            try { advanced.ClearTextPassword = credentialPassword; }
            catch (Exception ex) when (IsCredentialPropertyError(ex))
            {
                Diagnostic?.Invoke("RDP did not accept the temporary password.");
            }
        }
        connectRequested = true;
        try
        {
            ConnectWithFallback(client, secured, fbEnabled, startupApplied);
        }
        catch
        {
            connectRequested = false;
            ClearEphemeralCredentials();
            throw;
        }
    }

    internal static (int Width, int Height, int DesktopScaleFactor) CalculateSessionDisplay(Size screenBounds, int dpi)
    {
        var scale = Math.Min(1.0, Math.Min(3840.0 / screenBounds.Width, 2160.0 / screenBounds.Height));
        // The minimum takes precedence if an extreme aspect ratio cannot fit both limits.
        var width = Math.Clamp((int)Math.Round(screenBounds.Width * scale), 640, 3840);
        var height = Math.Clamp((int)Math.Round(screenBounds.Height * scale), 480, 2160);
        var percent = Math.Clamp((int)Math.Round(dpi * 100.0 / 96.0), 100, 500);
        return (width, height, DesktopScaleFactors.MinBy(factor => Math.Abs(factor - percent)));
    }

    private void TrySetDisplayProperty(string name, uint scale)
    {
        try
        {
            object value = scale;
            extended!.PutProperty(name, ref value);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or NotSupportedException)
        {
            Diagnostic?.Invoke($"RDP {name}={scale} unavailable (0x{ex.HResult:X8}); continuing without it.");
        }
    }

    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);

    private void ConnectWithFallback(dynamic client, dynamic secured, bool fbEnabled, bool startupApplied)
    {
        try
        {
            client.Connect();
            return;
        }
        catch (Exception ex) when ((fbEnabled || startupApplied) && ex is COMException or ArgumentException or NotSupportedException)
        {
            Diagnostic?.Invoke($"RDP Connect rejected optional settings (0x{ex.HResult:X8}); retrying with safe child-session defaults.");
        }

        if (fbEnabled)
        {
            try
            {
                object disabled = false;
                extended!.PutProperty("EnableFrameBufferRedirection", ref disabled);
            }
            catch (Exception ex) when (ex is COMException or ArgumentException or NotSupportedException) { }
            FrameBufferRedirectionSupported = false;
            try
            {
                client.Connect();
                Diagnostic?.Invoke("Connected after disabling EnableFrameBufferRedirection.");
                return;
            }
            catch (Exception ex) when (startupApplied && ex is COMException or ArgumentException or NotSupportedException)
            {
                Diagnostic?.Invoke($"RDP Connect still rejected StartProgram (0x{ex.HResult:X8}); clearing StartProgram and retrying.");
            }
        }

        if (startupApplied)
        {
            TrySetStartupProperty("WorkDir", () => secured.WorkDir = string.Empty, "continuing without WorkDir");
            TrySetStartupProperty("StartProgram", () => secured.StartProgram = string.Empty, "continuing without StartProgram");
            client.Connect();
            Diagnostic?.Invoke("Connected after clearing StartProgram; rely on RunOnce or manual agent launch.");
        }
    }

    private void TrySetStartupProperty(string property, Action set, string fallback)
    {
        try { set(); }
        catch (Exception ex) when (ex is COMException or ArgumentException or NotSupportedException)
        {
            Diagnostic?.Invoke($"RDP rejected {property} (0x{ex.HResult:X8}); {fallback}.");
        }
    }

    public void Disconnect()
    {
        SetInteractive(false);
        if (connectRequested && control is not null)
            ((dynamic)control).Disconnect();
    }

    // Call after SessionDisconnected; uses the same child-session settings and releases input ownership.
    public void Reconnect() => Connect();

    public bool SetInteractive(bool interactive)
    {
        var hwnd = IsHandleCreated ? Handle : IntPtr.Zero;
        if (interactive)
        {
            if (hwnd != IntPtr.Zero)
                EnableWindow(hwnd, true);
            Enabled = true;
            TabStop = true;
            IsInteractive = true;
            return true;
        }

        var hadFocus = IsInteractive || HasNativeFocus(hwnd);
        // Disable the native ActiveX subtree before moving keyboard focus out of it.
        if (hwnd != IntPtr.Zero)
            EnableWindow(hwnd, false);
        Enabled = false;
        TabStop = false;

        if (hadFocus && HasNativeFocus(hwnd))
        {
            var target = FallbackFocusTarget;
            if (target is not null && target != this && !Contains(target) && target.CanFocus)
            {
                target.Focus();
                if (HasNativeFocus(hwnd))
                {
                    SetFocus(target.Handle);
                    Diagnostic?.Invoke(HasNativeFocus(hwnd)
                        ? "Win32 SetFocus failed to release native RDP keyboard focus."
                        : "Released native RDP keyboard focus with Win32 SetFocus.");
                }
            }
            else
            {
                Diagnostic?.Invoke("Native RDP keyboard focus remains; no safe focus target is available.");
            }
        }

        if (HasNativeFocus(hwnd))
        {
            // Fail closed: do not claim Read-Only while the ActiveX subtree still holds native keyboard focus.
            if (hwnd != IntPtr.Zero)
                EnableWindow(hwnd, true);
            Enabled = true;
            TabStop = true;
            IsInteractive = true;
            Diagnostic?.Invoke("Refused transition to Read-Only because native RDP focus could not be released.");
            return false;
        }

        IsInteractive = false;
        return true;
    }

    private static bool HasNativeFocus(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;
        var focused = GetFocus();
        return focused != IntPtr.Zero && (focused == hwnd || IsChild(hwnd, focused));
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnableWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool enable);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr parent, IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
        !IsInteractive || base.ProcessCmdKey(ref msg, keyData);

    private void Post(Action action)
    {
        if (IsHandleCreated && !IsDisposed && !Disposing)
            BeginInvoke(action);
    }

    [ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpExtendedSettings
    {
        void PutProperty([MarshalAs(UnmanagedType.BStr)] string name, [In, MarshalAs(UnmanagedType.Struct)] ref object value);
        void GetProperty([MarshalAs(UnmanagedType.BStr)] string name, [MarshalAs(UnmanagedType.Struct)] out object value);
    }
}
