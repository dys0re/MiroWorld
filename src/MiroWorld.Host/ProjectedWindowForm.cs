using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.Host;

internal sealed class ProjectedWindowForm : Form
{
    private const int WmNcCalcSize = 0x0083, WmNcHitTest = 0x0084, WmNcLeftDown = 0x00A1;
    private const int WmInputLangChange = 0x0051, WmImeStartComposition = 0x010D,
        WmImeEndComposition = 0x010E, WmImeComposition = 0x010F;
    private const int HtClient = 1, HtCaption = 2;
    private readonly string appId;
    private readonly IFrameTransport channel;
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 16 };
    private readonly TaskbarUnityBridge taskbar = new();
    private readonly ToolTip readOnlyTip = new() { IsBalloon = true, ShowAlways = true };
    private readonly HashSet<MouseButtons> heldButtons = [];
    private readonly ModifierDeferredTracker keyboard = new();
    private readonly ProjectionTextAssembler textAssembler = new();
    private Bitmap? bitmap;
    private CaptionDragRect caption;
    private CursorOverlay cursor;
    private Point? localCursor;
    private Point frameAnchor, appliedAnchor;
    private Icon? windowIcon;
    private byte[] scratch = [];
    private uint? sequence;
    private long lastMove;
    private long? lastReadOnlyClick;
    private Size resizeStart;
    private Size frameBeforeResize;
    private long pendingResize;
    private bool inSizeMove;
    private bool disposed;
    private bool imeComposing, resettingInput, active, updatingImePos;
    private Point? lastHumanClick;

    protected override bool CanEnableIme => true;
    private bool CanForwardHumanInput => !disposed && !Disposing && !resettingInput &&
        OwnerRole == OwnerRole.Human && active && Focused;

    public OwnerRole OwnerRole { get; private set; }
    public event Action? ToggleOwner;
    public event Action? OpenTaskView;
    public event Action? ReadOnlyClicked;
    public event Action<WindowInputEvent>? InputEvent;
    public event Action<int, int>? ResizeRequested;

    internal int TargetPid { get; }
    public ProjectedWindowForm(WindowInfo window, IFrameTransport channel)
    {
        targetHwnd = window.Hwnd;
        TargetPid = window.Pid;
        this.channel = channel;
        appId = $"MiroWorld.Projection.P{Environment.ProcessId}.W{window.Hwnd:X}";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        Text = window.Title;
        Size = new Size(window.Width, window.Height);
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        DoubleBuffered = true;
        ResizeRedraw = false;
        BackColor = Color.FromArgb(24, 27, 32);
        taskbar.ToggleOwner += () => ToggleOwner?.Invoke();
        taskbar.OpenTaskView += () => OpenTaskView?.Invoke();
        taskbar.CloseProjection += Close;
        MouseMove += (_, e) => ForwardMouse(InputEventKind.MouseMove, e);
        MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && (ModifierKeys & Keys.Alt) != 0)
            {
                ReleaseCapture();
                var screen = PointToScreen(e.Location);
                SendMessage(Handle, WmNcLeftDown, HtCaption, (screen.X & 0xffff) | (screen.Y << 16));
                return;
            }
            if (e.Button == MouseButtons.Left && OwnerRole == OwnerRole.Agent &&
                (lastReadOnlyClick is not { } last || Stopwatch.GetElapsedTime(last) >= TimeSpan.FromSeconds(3)))
            {
                lastReadOnlyClick = Stopwatch.GetTimestamp();
                readOnlyTip.Show("Agent 托管中（只读）— 按 Ctrl+Alt+T 或在任务栏缩略图点击接管",
                    this, new Point(e.X + 12, e.Y + 16), 2200);
                ReadOnlyClicked?.Invoke();
            }
            ForwardMouse(InputEventKind.MouseDown, e);
        };
        MouseCaptureChanged += (_, _) => ReleaseLostButtons();
        MouseUp += (_, e) => ForwardMouse(InputEventKind.MouseUp, e);
        MouseWheel += (_, e) =>
        {
            // Windows can deliver wheel messages to the focused root instead of the hovered satellite.
            var screen = PointToScreen(e.Location);
            foreach (var hwnd in satelliteOrder.Reverse())
            {
                var satellite = satellites[hwnd];
                if (!satellite.Visible || !satellite.Bounds.Contains(screen)) continue;
                var local = satellite.PointToClient(screen);
                satellite.Forward(InputEventKind.MouseWheel, new MouseEventArgs(e.Button, e.Clicks, local.X, local.Y, e.Delta));
                return;
            }
            ForwardMouse(InputEventKind.MouseWheel, e);
        };
        KeyDown += (_, e) => ForwardKeyDown(e);
        KeyUp += (_, e) => ForwardKeyUp(e);
        KeyPress += (_, e) => ForwardText(e);
        ResizeBegin += (_, _) =>
        {
            resizeStart = ClientSize;
            inSizeMove = true;
        };
        ResizeEnd += (_, _) =>
        {
            inSizeMove = false;
            if (channel is IProjectionFrameTransport) SyncSatellites();
            else ApplyFrameRegion();
            if (OwnerRole == OwnerRole.Human && WindowState == FormWindowState.Normal && ClientSize != resizeStart)
            {
                frameBeforeResize = bitmap?.Size ?? Size.Empty;
                pendingResize = Stopwatch.GetTimestamp();
                ResizeRequested?.Invoke(Math.Clamp(ClientSize.Width, 160, 3840), Math.Clamp(ClientSize.Height, 120, 2160));
            }
        };
        SetOwnerRole(window.Owner);
        refresh.Tick += (_, _) => ReadFrame();
        refresh.Start();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00040000; // WS_EX_APPWINDOW
            cp.Style |= 0x00040000 | 0x00080000 | 0x00020000; // THICKFRAME | SYSMENU | MINIMIZEBOX
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        appliedRegions = null;
        customRegion = false;
        base.OnHandleCreated(e);
        if (channel is IProjectionFrameTransport) SyncSatellites();
        else ApplyFrameRegion();
        TaskbarUnityBridge.SetAppUserModelId(Handle, appId);
        // Windows 11 shell decorations; unsupported attributes safely return a failing HRESULT.
        DwmSetWindowAttribute(Handle, 34, 0xFFFFFFFEu, sizeof(uint)); // DWMWA_BORDER_COLOR / DWMWA_COLOR_NONE
        DwmSetWindowAttribute(Handle, 33, 1, sizeof(uint)); // DWMWA_WINDOW_CORNER_PREFERENCE / DWMWCP_DONOTROUND
        ApplyIcon();
        ApplyImeState();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        ResetHumanInput(emitKeyUp: false);
        taskbar.DetachWindow();
        base.OnHandleDestroyed(e);
    }

    protected override void OnActivated(EventArgs e)
    {
        active = true;
        base.OnActivated(e);
        ApplyImeState();
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        ApplyImeState();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        ResetHumanInput(emitKeyUp: OwnerRole == OwnerRole.Human);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        active = false;
        ResetHumanInput(emitKeyUp: OwnerRole == OwnerRole.Human);
        base.OnDeactivate(e);
    }

    private void ApplyImeState()
    {
        if (disposed || Disposing || !IsHandleCreated || resettingInput)
            return;
        if (!CanForwardHumanInput)
        {
            ImeMode = ImeMode.Disable;
            return;
        }

        ImeMode = ImeMode.NoControl;
        HostIme.EnsureContext(Handle);
        UpdateImePosition();
    }

    private void UpdateImePosition()
    {
        if (updatingImePos || !IsHandleCreated || !CanForwardHumanInput)
            return;
        updatingImePos = true;
        try { HostIme.UpdatePosition(Handle, lastHumanClick, ClientSize, DeviceDpi); }
        finally { updatingImePos = false; }
    }

    private void ResetHumanInput(bool emitKeyUp)
    {
        if (resettingInput)
            return;
        resettingInput = true;
        try
        {
            if (IsHandleCreated)
                HostIme.CancelComposition(Handle);
            imeComposing = false;
            textAssembler.Reset();
            ReleaseKeys(emitKeyUp);
            ImeMode = ImeMode.Disable;
        }
        finally { resettingInput = false; }
    }

    private void ReleaseKeys(bool emitKeyUp)
    {
        foreach (var input in keyboard.ReleaseAll(emitKeyUp))
            EmitInput(input);
    }

    protected override void WndProc(ref Message m)
    {
        FocusDiagnostics.Trace(this, m);
        switch (m.Msg)
        {
            case WmImeStartComposition:
                if (CanForwardHumanInput)
                {
                    ReleaseKeys(emitKeyUp: true);
                    imeComposing = true;
                    UpdateImePosition();
                }
                base.WndProc(ref m);
                return;
            case WmImeComposition:
                UpdateImePosition();
                // WinForms KeyPress is the sole source of committed text.
                base.WndProc(ref m);
                return;
            case WmImeEndComposition:
                try { base.WndProc(ref m); }
                finally { imeComposing = false; }
                return;
            case WmInputLangChange:
                base.WndProc(ref m);
                ApplyImeState();
                return;
        }
        if (m.Msg is 0xA3 or 0xA4 or 0xA5 && m.WParam == HtCaption)
        {
            m.Result = 0;
            return;
        }
        if (m.Msg == WmNcCalcSize)
        {
            m.Result = 0; // Keep the native sizing behavior, but make the entire HWND client area.
            return;
        }
        if (m.Msg == WmNcHitTest && WindowState == FormWindowState.Normal)
        {
            var packed = unchecked((int)(long)m.LParam);
            var point = PointToClient(new Point((short)packed, (short)(packed >> 16)));
            m.Result = ResolveHitTest(point, ClientSize, bitmap?.Size ?? Size.Empty, frameAnchor, caption,
                (ModifierKeys & Keys.Alt) != 0, heldButtons.Count != 0);
            return;
        }
        if (taskbar.ProcessMessage(m.HWnd, m.Msg, m.WParam))
            return;
        base.WndProc(ref m);
    }

    internal static int ResolveHitTest(Point clientPoint, Size clientSize, Size frameSize, Point anchor,
        CaptionDragRect caption, bool altHeld, bool hasHeldButtons)
    {
        if (!new Rectangle(Point.Empty, clientSize).Contains(clientPoint) || altHeld)
            return HtClient;
        var edge = HitTest(clientPoint, clientSize);
        if (edge != HtClient)
            return edge;
        if (frameSize.Width <= 0 || frameSize.Height <= 0 || !caption.IsValid || hasHeldButtons)
            return HtClient;
        var point = ToMainWindowPoint(clientPoint, clientSize, frameSize, anchor);
        return (ulong)((long)point.X - caption.X) < (ulong)caption.Width &&
            (ulong)((long)point.Y - caption.Y) < (ulong)caption.Height ? HtCaption : HtClient;
    }

    internal static int HitTest(Point point, Size size)
    {
        var x = point.X < Math.Min(6, size.Width / 2) ? -1 : point.X >= size.Width - 6 ? 1 : 0;
        var y = point.Y < Math.Min(6, size.Height / 2) ? -1 : point.Y >= size.Height - 6 ? 1 : 0;
        return (x, y) switch
        {
            (-1, -1) => 13, (0, -1) => 12, (1, -1) => 14,
            (-1, 0) => 10, (1, 0) => 11,
            (-1, 1) => 16, (0, 1) => 15, (1, 1) => 17,
            _ => HtClient
        };
    }

    protected override bool IsInputKey(Keys keyData)
    {
        if (imeComposing || ProjectionKeyboard.IsHostKey(keyData))
            return base.IsInputKey(keyData);
        return (keyData & Keys.KeyCode) is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Home or
            Keys.End or Keys.PageUp or Keys.PageDown or Keys.Tab or Keys.Enter or Keys.Escape || base.IsInputKey(keyData);
    }

    protected override bool ProcessDialogKey(Keys keyData) =>
        !(imeComposing && (keyData & Keys.KeyCode) is Keys.Enter or Keys.Escape or Keys.Tab) && base.ProcessDialogKey(keyData);

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != (Keys.Control | Keys.Alt | Keys.T))
            return base.ProcessCmdKey(ref msg, keyData);
        if (((long)msg.LParam & (1L << 30)) == 0) // Ignore auto-repeat, like MOD_NOREPEAT.
            ToggleOwner?.Invoke();
        return true;
    }

    // The incoming icon is owned by this form; null means update the title only.
    public void UpdateWindowMetadata(string title, Icon? icon)
    {
        if (disposed)
        {
            icon?.Dispose();
            return;
        }
        if (Text != title)
            Text = title;
        if (icon is null || ReferenceEquals(icon, windowIcon))
            return;
        var previous = windowIcon;
        windowIcon = icon;
        ApplyIcon();
        previous?.Dispose();
    }

    private void ApplyIcon()
    {
        if (windowIcon is null || !IsHandleCreated)
            return;
        SendMessage(Handle, 0x0080, 1, windowIcon.Handle); // WM_SETICON / ICON_BIG
        SendMessage(Handle, 0x0080, 0, windowIcon.Handle); // WM_SETICON / ICON_SMALL
    }

    public void SetOwnerRole(OwnerRole role)
    {
        OwnerRole = role;
        if (role != OwnerRole.Human)
        {
            heldButtons.Clear();
            ResetHumanInput(emitKeyUp: false);
            Capture = false;
            foreach (var satellite in satellites.Values) satellite.Capture = false;
        }
        else
            ApplyImeState();
        taskbar.UpdateOwnerState(role);
        UpdateCursor();
        foreach (var satellite in satellites.Values) satellite.UpdateCursor(cursor, role == OwnerRole.Agent);
        Invalidate();
    }

    internal void ReleaseLostButtons()
    {
        if (disposed || Disposing || inSizeMove || heldButtons.Count == 0 || Capture || satellites.Values.Any(s => s.Capture))
            return;
        var point = PointToClient(MousePosition);
        foreach (var button in heldButtons.Order().ToArray())
            ForwardMouse(InputEventKind.MouseUp, new MouseEventArgs(button, 0, point.X, point.Y, 0));
        heldButtons.Clear();
    }

    internal static bool AllowMouse(InputEventKind kind, bool held, bool focused) =>
        kind != InputEventKind.MouseMove || held || focused;

    internal void ForwardMouse(InputEventKind kind, MouseEventArgs e, SatelliteWindowForm? satellite = null, Point? guest = null)
    {
        if (OwnerRole != OwnerRole.Human || !AllowMouse(kind, heldButtons.Count != 0, CanForwardHumanInput))
            return;
        var rect = ClientRectangle;
        if (bitmap is null || rect.Width <= 0 || rect.Height <= 0 || (satellite == null && !rect.Contains(e.Location) && (heldButtons.Count == 0 ||
            kind is InputEventKind.MouseDown or InputEventKind.MouseWheel)))
            return;
        var button = e.Button switch
        {
            MouseButtons.Left => MouseButtonKind.Left,
            MouseButtons.Right => MouseButtonKind.Right,
            MouseButtons.Middle => MouseButtonKind.Middle,
            _ => (MouseButtonKind?)null
        };
        Control source = satellite ?? (Control)this;
        var rootPoint = satellite == null ? e.Location : PointToClient(satellite.PointToScreen(e.Location));
        switch (kind)
        {
            case InputEventKind.MouseMove:
                var now = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(lastMove, now) < TimeSpan.FromMilliseconds(heldButtons.Count > 0 ? 16 : 30))
                    return;
                lastMove = now;
                break;
            case InputEventKind.MouseDown:
                if (button is null || !heldButtons.Add(e.Button))
                    return;
                if (!source.Capture)
                    source.Capture = true;
                keyboard.FlushPendingModifiers(EmitInput);
                if (e.Button == MouseButtons.Left)
                {
                    lastHumanClick = rootPoint;
                    UpdateImePosition();
                }
                break;
            case InputEventKind.MouseUp:
                if (button is null || !heldButtons.Remove(e.Button))
                    return;
                if (heldButtons.Count == 0 && source.Capture)
                    source.Capture = false;
                break;
        }
        var (nx, ny) = NormalizePoint(rootPoint, ClientSize);
        // Also send exact pixels because the existing M3 normalized-only input uses length - 1.
        var dragging = kind == InputEventKind.MouseUp || (kind == InputEventKind.MouseMove && heldButtons.Count > 0);
        var point = guest ?? ToMainWindowPoint(e.Location, rect.Size, bitmap.Size, frameAnchor, clamp: !dragging);
        InputEvent?.Invoke(new(kind, OwnerRole.Human, nx, ny, point.X, point.Y, button, WheelDelta: e.Delta));
    }

    internal static Point ToMainWindowPoint(Point point, Size client, Size frame, Point anchor, bool clamp = true)
    {
        if (!clamp)
        {
            if (client == frame)
                return new Point(point.X - anchor.X, point.Y - anchor.Y);
            return new Point(
                (int)Math.Round(point.X * (double)frame.Width / Math.Max(1, client.Width)) - anchor.X,
                (int)Math.Round(point.Y * (double)frame.Height / Math.Max(1, client.Height)) - anchor.Y);
        }

        var (nx, ny) = NormalizePoint(point, client);
        var x = Math.Clamp(client.Width == frame.Width ? point.X : (int)(nx * frame.Width), 0, frame.Width - 1);
        var y = Math.Clamp(client.Height == frame.Height ? point.Y : (int)(ny * frame.Height), 0, frame.Height - 1);
        return new Point(x - anchor.X, y - anchor.Y);
    }

    internal static (double X, double Y) NormalizePoint(Point point, Size client) =>
        (Math.Clamp((double)point.X / Math.Max(1, client.Width), 0, 1),
         Math.Clamp((double)point.Y / Math.Max(1, client.Height), 0, 1));

    private void ForwardKeyDown(KeyEventArgs e)
    {
        var winHeld = (GetKeyState(0x5B) & 0x8000) != 0 || (GetKeyState(0x5C) & 0x8000) != 0;
        var route = ProjectionKeyboard.ClassifyKeyDown(e.KeyCode, e.Modifiers, CanForwardHumanInput, imeComposing, winHeld);
        if (route == ProjectionKeyRoute.Raw &&
            (e.Control || e.Alt || e.KeyCode is Keys.Enter or Keys.Escape or Keys.Tab or Keys.Back))
            e.SuppressKeyPress = true;
        keyboard.KeyDown(e.KeyCode, route, EmitInput);
    }

    private void ForwardKeyUp(KeyEventArgs e)
    {
        if (CanForwardHumanInput && keyboard.KeyUp(e.KeyCode) is { } input)
        {
            e.Handled = true;
            EmitInput(input);
        }
    }

    private void ForwardText(KeyPressEventArgs e)
    {
        if (!CanForwardHumanInput)
            return;
        e.Handled = true;
        if (textAssembler.Push(e.KeyChar) is { } text)
            EmitInput(new(InputEventKind.TextInput, OwnerRole.Human, Text: text));
    }

    private void EmitInput(WindowInputEvent input) => InputEvent?.Invoke(input);

    private readonly long targetHwnd;
    private readonly Dictionary<long, SatelliteWindowForm> satellites = [];
    private readonly Dictionary<long, ulong> appliedVersions = [];
    private long[] satelliteOrder = [];

    private void ApplyProjection(ProjectionFrameInfo frame)
    {
        var root = frame.Root;
        if (root.Hwnd != targetHwnd) return;
        caption = frame.Caption;
        cursor = frame.Cursor;
        var size = new Size(root.Width, root.Height);
        var resized = bitmap?.Size != size;
        if (resized || appliedVersions.GetValueOrDefault(root.Hwnd) != root.ContentVersion)
        {
            Upload(ref bitmap, scratch.AsSpan(0, (int)root.ByteCount), root.Width, root.Height, root.Stride);
            appliedVersions[root.Hwnd] = root.ContentVersion;
            if (resized && !inSizeMove && WindowState == FormWindowState.Normal && ClientSize != size)
                SetWindowPos(Handle, 0, Location.X, Location.Y, size.Width, size.Height,
                    SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder | SwpNoCopyBits | 2);
            Invalidate();
        }

        var order = frame.Surfaces.Skip(1).Select(s => s.Hwnd).ToArray();
        var reorder = !order.AsSpan().SequenceEqual(satelliteOrder);
        if (reorder)
        {
            foreach (var hwnd in satelliteOrder)
                if (!order.Contains(hwnd))
                {
                    satellites.Remove(hwnd, out var removed);
                    appliedVersions.Remove(hwnd);
                    removed?.Dispose();
                }
            satelliteOrder = order;
        }
        foreach (var s in frame.Surfaces.AsSpan(1))
        {
            if (!satellites.TryGetValue(s.Hwnd, out var satellite))
                satellites.Add(s.Hwnd, satellite = new SatelliteWindowForm(this, s.Hwnd));
            var moved = resized || s.OffsetX != satellite.OffsetX || s.OffsetY != satellite.OffsetY ||
                satellite.AppliedContentVersion == 0;
            satellite.OffsetX = s.OffsetX;
            satellite.OffsetY = s.OffsetY;
            if (satellite.AppliedContentVersion != s.ContentVersion)
            {
                moved |= satellite.FrameSize != new Size(s.Width, s.Height);
                satellite.UpdateBitmap(scratch.AsSpan(s.PixelOffset, (int)s.ByteCount), s.Width, s.Height, s.Stride, s.ContentVersion);
                appliedVersions[s.Hwnd] = s.ContentVersion;
            }
            if (moved) SyncSatellite(satellite);
            satellite.UpdateCursor(cursor, OwnerRole == OwnerRole.Agent);
        }
        UpdateCursor();
        if (reorder) OrderSatellites();
    }

    private void UpdateCursor()
    {
        var next = MapAgentCursor(cursor, OwnerRole == OwnerRole.Agent, Point.Empty, bitmap?.Size ?? Size.Empty);
        if (next == localCursor) return;
        localCursor = next;
        Invalidate();
    }

    internal static Point? MapAgentCursor(CursorOverlay cursor, bool agentOwned, Point offset, Size frame)
    {
        if (!agentOwned || !cursor.Visible) return null;
        var x = (long)cursor.X - offset.X;
        var y = (long)cursor.Y - offset.Y;
        return x >= 0 && y >= 0 && x < frame.Width && y < frame.Height ? new Point((int)x, (int)y) : null;
    }

    internal static void PaintLocalCursor(Graphics graphics, Point point, Size frame, Size client) =>
        DrawAgentCursor(graphics, (int)((long)point.X * client.Width / frame.Width),
            (int)((long)point.Y * client.Height / frame.Height));

    private void SyncSatellite(SatelliteWindowForm satellite)
    {
        if (WindowState == FormWindowState.Minimized || !Visible)
        {
            satellite.Hide();
            return;
        }
        satellite.SyncPosition(Location, ClientSize, bitmap!.Size);
        if (!satellite.Visible) satellite.Show(this);
    }

    private void OrderSatellites()
    {
        foreach (var hwnd in satelliteOrder)
            if (satellites[hwnd].Visible)
                SetWindowPos(satellites[hwnd].Handle, 0, 0, 0, 0, 0, SwpNoActivate | SwpNoOwnerZOrder | 3);
    }

    private void SyncSatellites()
    {
        if (disposed || satellites == null || bitmap == null) return;
        var restoring = Visible && WindowState != FormWindowState.Minimized && satellites.Values.Any(s => !s.Visible);
        foreach (var satellite in satellites.Values) SyncSatellite(satellite);
        if (restoring) OrderSatellites();
    }

    protected override void OnMove(EventArgs e)
    {
        base.OnMove(e);
        SyncSatellites();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        SyncSatellites();
    }

    internal void ReadFrame()
    {
        if (channel is IProjectionFrameTransport projection)
        {
            if (projection.TryReadProjectionFrame(ref scratch, out var snapshot, ref sequence, appliedVersions))
                ApplyProjection(snapshot);
            return;
        }
        var updated = channel.TryReadFrame(ref scratch, out var frame, ref sequence);
        if (updated)
            UpdateFrame(frame);
        if (bitmap is null)
            return;

        // Avoid snapping back to a frame captured before the resize RPC.
        var waitingForResize = pendingResize != 0 && bitmap.Size == frameBeforeResize && frameAnchor == appliedAnchor &&
            Stopwatch.GetElapsedTime(pendingResize) < TimeSpan.FromMilliseconds(750);
        if (inSizeMove || WindowState != FormWindowState.Normal || waitingForResize)
        {
            if (updated)
            {
                ApplyFrameRegion(redraw: false);
                Invalidate();
            }
            return;
        }
        pendingResize = 0;
        if (ClientSize != bitmap.Size || frameAnchor != appliedAnchor)
        {
            // WM_NCCALCSIZE makes native window size equal to client size. Move and resize together.
            var origin = Reanchor(Location, appliedAnchor, frameAnchor);
            if (SetWindowPos(Handle, 0, origin.X, origin.Y, bitmap.Width, bitmap.Height,
                SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder | SwpNoCopyBits | SwpNoRedraw))
                appliedAnchor = frameAnchor;
            ApplyFrameRegion(redraw: false);
            RedrawWindow(Handle, 0, 0, RdwInvalidate | RdwUpdateNow | RdwNoErase);
        }
        else
        {
            if (updated || appliedRegions is null)
                ApplyFrameRegion(redraw: false);
            if (updated)
                Invalidate();
        }
    }

    internal static Point Reanchor(Point origin, Point oldAnchor, Point newAnchor) =>
        new(origin.X + oldAnchor.X - newAnchor.X, origin.Y + oldAnchor.Y - newAnchor.Y);

    internal static unsafe void Upload(ref Bitmap? bitmap, ReadOnlySpan<byte> pixels, int width, int height, int stride)
    {
        if (bitmap?.Size != new Size(width, height))
        {
            var replacement = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            bitmap?.Dispose();
            bitmap = replacement;
        }
        var bits = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try
        {
            if (bits.Stride == stride && stride == width * 4)
                pixels.CopyTo(new Span<byte>((void*)bits.Scan0, stride * height));
            else
                for (var row = 0; row < height; row++)
                    pixels.Slice(row * stride, width * 4).CopyTo(new Span<byte>((void*)(bits.Scan0 + row * bits.Stride), width * 4));
        }
        finally { bitmap.UnlockBits(bits); }
    }

    private void UpdateFrame(FrameInfo frame)
    {
        Upload(ref bitmap, scratch.AsSpan(0, frame.Stride * frame.Height), frame.Width, frame.Height, frame.Stride);
        frameRegions = frame.Regions;
        caption = frame.Caption;
        frameAnchor = new Point(frame.AnchorOffsetX, frame.AnchorOffsetY);
    }

    private RegionRect[]? frameRegions;
    private Rectangle[]? appliedRegions;
    private Size appliedSize;
    private bool customRegion, applyingRegion;

    internal static Rectangle[] ResolveDisplayRegions(Size clientSize, Size frameSize, RegionRect[]? regions)
    {
        if (regions is not { Length: > 0 } || frameSize.Width <= 0 || frameSize.Height <= 0)
            return [new Rectangle(Point.Empty, clientSize)];
        static int Scale(int edge, int client, int frame) => (int)(((long)edge * client + frame / 2) / frame);
        var result = new Rectangle[regions.Length];
        for (var i = 0; i < regions.Length; i++)
        {
            var r = regions[i];
            result[i] = Rectangle.FromLTRB(Scale(r.X, clientSize.Width, frameSize.Width),
                Scale(r.Y, clientSize.Height, frameSize.Height), Scale(r.X + r.Width, clientSize.Width, frameSize.Width),
                Scale(r.Y + r.Height, clientSize.Height, frameSize.Height));
        }
        return result;
    }

    internal static bool IsFullRectangular(Size clientSize, Rectangle[] displayRegions) =>
        displayRegions.Length == 0 || Array.Exists(displayRegions, r => r == new Rectangle(Point.Empty, clientSize));

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (channel is IProjectionFrameTransport)
        {
            SyncSatellites();
            Invalidate(); // Repaint the border and the cursor at its new client scale.
        }
        else ApplyFrameRegion();
    }

    private void ApplyFrameRegion(bool redraw = true)
    {
        if (applyingRegion || disposed || !IsHandleCreated || bitmap is null || ClientSize.Width <= 0 || ClientSize.Height <= 0)
            return;
        var size = ClientSize;
        var regions = ResolveDisplayRegions(size, bitmap.Size, frameRegions);
        if (size == appliedSize && regions.AsSpan().SequenceEqual(appliedRegions)) return;
        applyingRegion = true;
        try
        {
            if (IsFullRectangular(size, regions))
            {
                if (customRegion && SetWindowRgn(Handle, 0, redraw) == 0) return;
                customRegion = false;
            }
            else
            {
                if (!InstallRegion(regions, redraw)) return;
                customRegion = true;
            }
            appliedSize = size;
            appliedRegions = regions;
        }
        finally { applyingRegion = false; }
    }

    private bool InstallRegion(Rectangle[] regions, bool redraw)
    {
        var combined = CreateRectRgn(0, 0, 0, 0);
        if (combined == 0) return false;
        try
        {
            foreach (var rect in regions)
            {
                var member = CreateRectRgn(rect.Left, rect.Top, rect.Right, rect.Bottom);
                if (member == 0) return false;
                try { if (CombineRgn(combined, combined, member, 2) == 0) return false; } // RGN_OR
                finally { DeleteObject(member); }
            }
            if (SetWindowRgn(Handle, combined, redraw) == 0) return false;
            combined = 0; // Windows owns the region now.
            return true;
        }
        finally { if (combined != 0) DeleteObject(combined); }
    }

    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint dest, nint first, nint second, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);

    private const uint SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010, SwpNoOwnerZOrder = 0x0200,
        SwpNoCopyBits = 0x0100, SwpNoRedraw = 0x0008;
    private const uint RdwInvalidate = 0x0001, RdwUpdateNow = 0x0100, RdwNoErase = 0x0020;

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(nint hwnd, nint updateRect, nint updateRegion, uint flags);

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (bitmap is null)
            base.OnPaintBackground(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (bitmap is { } frame)
        {
            e.Graphics.CompositingMode = CompositingMode.SourceCopy;
            if (ClientRectangle.Size == frame.Size)
                e.Graphics.DrawImageUnscaled(frame, 0, 0);
            else
            {
                e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                e.Graphics.DrawImage(frame, ClientRectangle, 0, 0, frame.Width, frame.Height, GraphicsUnit.Pixel);
            }
            e.Graphics.CompositingMode = CompositingMode.SourceOver;
        }
        else
            TextRenderer.DrawText(e.Graphics, "正在等待子会话窗口帧…", Font, ClientRectangle, Color.WhiteSmoke,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        var main = appliedRegions is { Length: > 0 } ? appliedRegions[0] : ClientRectangle;
        DrawOwnershipBorder(e.Graphics, main, OwnerRole);
        if (OwnerRole == OwnerRole.Agent && bitmap is { } source && localCursor is { } point)
            PaintLocalCursor(e.Graphics, point, source.Size, ClientSize);
    }

    private static readonly Color AgentCyan = Color.FromArgb(0x00, 0xD2, 0xFF);
    private static readonly Color AgentViolet = Color.FromArgb(0x8B, 0x5C, 0xF6);

    internal static void DrawOwnershipBorder(Graphics graphics, Rectangle bounds, OwnerRole role)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        var agent = role == OwnerRole.Agent;
        var thickness = agent ? 3 : 2;
        using var gradient = new LinearGradientBrush(bounds,
            agent ? AgentCyan : Color.FromArgb(0xF5, 0x9E, 0x0B),
            agent ? AgentViolet : Color.FromArgb(0xFB, 0x71, 0x85), LinearGradientMode.ForwardDiagonal);
        if (agent)
        {
            gradient.InterpolationColors = new ColorBlend
            {
                Colors = [AgentCyan, Color.FromArgb(0x3B, 0x82, 0xF6), AgentViolet],
                Positions = [0f, 0.5f, 1f]
            };
        }

        // Fill a pixel-aligned ring rather than centering a stroke over the client edge.
        using var ring = new GraphicsPath(FillMode.Alternate);
        ring.AddRectangle(bounds);
        var inside = Rectangle.Inflate(bounds, -thickness, -thickness);
        if (inside.Width > 0 && inside.Height > 0) ring.AddRectangle(inside);
        var state = graphics.Save();
        try
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.FillPath(gradient, ring);
        }
        finally { graphics.Restore(state); }
    }

    internal static void DrawAgentCursor(Graphics graphics, int x, int y)
    {
        var state = graphics.Save();
        try
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.CompositingMode = CompositingMode.SourceOver;
            graphics.TranslateTransform(x, y);
            using var halo = new SolidBrush(Color.FromArgb(55, AgentCyan));
            graphics.FillEllipse(halo, -5, -5, 10, 10);

            using var gradient = new LinearGradientBrush(new Rectangle(0, 0, 13, 16),
                AgentCyan, AgentViolet, LinearGradientMode.ForwardDiagonal);
            using var arrow = new GraphicsPath();
            arrow.AddPolygon(new PointF[] { new(0, 0), new(12.5f, 9), new(7.5f, 9.5f), new(10, 14.5f),
                new(7, 16), new(4.5f, 11), new(1, 14) });
            using var outline = new Pen(Color.White, 1.5f) { LineJoin = LineJoin.Round };
            graphics.FillPath(gradient, arrow);
            graphics.DrawPath(outline, arrow);
        }
        finally { graphics.Restore(state); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            foreach (var satellite in satellites.Values) satellite.Dispose();
            satellites.Clear();
            refresh.Dispose();
            readOnlyTip.Dispose();
            taskbar.Dispose();
            try { base.Dispose(true); }
            finally
            {
                windowIcon?.Dispose();
                bitmap?.Dispose();
                channel.Dispose();
            }
        }
        else
            base.Dispose(disposing);
    }

    [DllImport("user32.dll")]
    internal static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern short GetKeyState(int virtualKey);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, uint attribute, in uint value, int size);
}
