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
    private readonly (int Id, Delegate Handler)[] sinks;
    private object? control;
    private IMsRdpExtendedSettings? extended;
    private bool connectRequested;
    private int attachedSinks;
    private string? initialProgram;
    private string? startupDirectory;

    public RdpChildSessionHost(Guid clsid) : base(clsid.ToString("B"))
    {
        ClassId = clsid;
        sinks =
        [
            (2, (Action)(() => Post(() => Diagnostic?.Invoke("RDP transport connected; waiting for child logon.")))),
            (3, (Action)(() => Post(() => LoginCompleted?.Invoke()))),
            (4, (Action<int>)(reason => Post(() =>
            {
                connectRequested = false;
                SetInteractive(false);
                SessionDisconnected?.Invoke(reason);
            }))),
            (10, (Action<int>)(code => Post(() => FatalError?.Invoke(code)))),
            (11, (Action<int>)(code => Post(() => Diagnostic?.Invoke($"RDP warning: {code}.")))),
            (22, (Action<int>)(code => Post(() => Diagnostic?.Invoke($"RDP logon error: {code}."))))
        ];
        SetInteractive(false);
    }

    public Guid ClassId { get; }
    public bool? FrameBufferRedirectionSupported { get; private set; }
    public bool IsInteractive { get; private set; }
    public event Action? LoginCompleted;
    public event Action<int>? SessionDisconnected;
    public event Action<int>? FatalError;
    public event Action<string>? Diagnostic;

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

    public void Connect()
    {
        EnsureAvailable();
        if (connectRequested)
            throw new InvalidOperationException("RDP is already connecting or connected.");
        SetInteractive(false);
        FrameBufferRedirectionSupported = null;
        dynamic client = control!;
        client.Server = "localhost";
        client.DesktopWidth = Math.Clamp(ClientSize.Width, 640, 1920);
        client.DesktopHeight = Math.Clamp(ClientSize.Height, 480, 1080);
        client.ColorDepth = 32;
        dynamic advanced = client.AdvancedSettings7;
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
        try
        {
            enabled = true;
            extended.PutProperty("EnableFrameBufferRedirection", ref enabled);
            FrameBufferRedirectionSupported = true;
        }
        catch (COMException ex)
        {
            FrameBufferRedirectionSupported = false;
            Diagnostic?.Invoke($"Frame-buffer redirection unavailable (0x{ex.HResult:X8}); continuing with embedded RDP.");
        }

        if (initialProgram is not null)
        {
            try
            {
                secured.WorkDir = startupDirectory ?? string.Empty;
                secured.StartProgram = initialProgram;
            }
            catch (COMException ex)
            {
                Diagnostic?.Invoke($"RDP rejected the initial program (0x{ex.HResult:X8}); start the agent inside the child desktop.");
            }
        }
        connectRequested = true;
        try { client.Connect(); }
        catch { connectRequested = false; throw; }
    }

    public void Disconnect()
    {
        SetInteractive(false);
        if (connectRequested && control is not null)
            ((dynamic)control).Disconnect();
    }

    // Call after SessionDisconnected; uses the same child-session settings and releases input ownership.
    public void Reconnect() => Connect();

    public void SetInteractive(bool interactive)
    {
        if (!interactive && ContainsFocus)
            Parent?.SelectNextControl(this, forward: true, tabStopOnly: true, nested: true, wrap: true);
        IsInteractive = interactive;
        TabStop = interactive;
        // Disables the ActiveX window subtree, not just WinForms mouse events. Disabled windows still paint.
        Enabled = interactive;
    }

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
