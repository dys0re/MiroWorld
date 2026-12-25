using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.Host;

internal sealed class ProjectedWindowForm : Form
{
    private readonly IFrameTransport channel;
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 67 };
    private readonly FramePanel surface = new() { Dock = DockStyle.Fill };
    private readonly Label badge = new() { AutoSize = true, Padding = new Padding(8, 7, 8, 7) };
    private readonly Button toggle = new() { AutoSize = true };
    private byte[] scratch = [];
    private uint? sequence;
    public OwnerRole OwnerRole { get; private set; }
    public event Action? ToggleOwner;
    public event Action<WindowInputEvent>? InputEvent;
    public event Action<int, int>? ResizeRequested;
    private readonly HashSet<MouseButtons> heldButtons = [];
    private readonly HashSet<Keys> forwardedKeys = [];
    private long lastMove;
    private Size resizeStart;
    private char? highSurrogate;

    public ProjectedWindowForm(WindowInfo window, IFrameTransport channel)
    {
        this.channel = channel;
        Text = $"{window.Title} - MiroWorld Projection";
        ClientSize = new Size(Math.Clamp(window.Width, 450, 1080), Math.Clamp(window.Height, 260, 720));
        MinimumSize = new Size(420, 210);
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, BackColor = Color.WhiteSmoke };
        var caption = new Label { Text = window.Title, AutoEllipsis = true, Size = new Size(190, 28),
            TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 0, 0), UseMnemonic = false };
        var close = new Button { Text = "关闭投射", AutoSize = true };
        toolbar.Controls.AddRange([caption, badge, toggle, close]);
        Controls.Add(surface);
        Controls.Add(toolbar);
        toggle.Click += (_, _) => ToggleOwner?.Invoke();
        close.Click += (_, _) => Close();
        surface.MouseMove += (_, e) => ForwardMouse(InputEventKind.MouseMove, e);
        surface.MouseDown += (_, e) => ForwardMouse(InputEventKind.MouseDown, e);
        surface.MouseUp += (_, e) => ForwardMouse(InputEventKind.MouseUp, e);
        surface.MouseWheel += (_, e) => ForwardMouse(InputEventKind.MouseWheel, e);
        surface.KeyDown += (_, e) => ForwardKeyDown(e);
        surface.KeyUp += (_, e) =>
        {
            if (OwnerRole == OwnerRole.Human && forwardedKeys.Remove(e.KeyCode))
            {
                e.Handled = true;
                InputEvent?.Invoke(new(InputEventKind.KeyUp, OwnerRole.Human, VirtualKey: (ushort)e.KeyCode));
            }
        };
        surface.KeyPress += (_, e) => ForwardText(e);
        ResizeBegin += (_, _) => resizeStart = surface.ClientSize;
        ResizeEnd += (_, _) =>
        {
            if (OwnerRole == OwnerRole.Human && WindowState == FormWindowState.Normal && surface.ClientSize != resizeStart)
                ResizeRequested?.Invoke(Math.Clamp(surface.Width, 160, 3840), Math.Clamp(surface.Height, 120, 2160));
        };
        SetOwnerRole(window.Owner);
        refresh.Tick += (_, _) => ReadFrame();
        refresh.Start();
    }

    public void SetOwnerRole(OwnerRole role)
    {
        OwnerRole = role;
        if (role != OwnerRole.Human)
        {
            heldButtons.Clear();
            forwardedKeys.Clear();
            highSurrogate = null;
            surface.Capture = false;
        }
        badge.Text = role == OwnerRole.Human ? "Human - Interactive" : "Agent - READ ONLY";
        badge.BackColor = role == OwnerRole.Human ? Color.PeachPuff : Color.Gold;
        toggle.Text = role == OwnerRole.Human ? "归还 Agent" : "接管";
    }

    private void ForwardMouse(InputEventKind kind, MouseEventArgs e)
    {
        if (OwnerRole != OwnerRole.Human)
            return;
        var rect = surface.ImageBounds;
        if (rect.IsEmpty || (!rect.Contains(e.Location) && (heldButtons.Count == 0 ||
            kind is InputEventKind.MouseDown or InputEventKind.MouseWheel)))
            return;
        var button = e.Button switch
        {
            MouseButtons.Left => MouseButtonKind.Left,
            MouseButtons.Right => MouseButtonKind.Right,
            MouseButtons.Middle => MouseButtonKind.Middle,
            _ => (MouseButtonKind?)null
        };
        switch (kind)
        {
            case InputEventKind.MouseMove:
                var now = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(lastMove, now) < TimeSpan.FromMilliseconds(30))
                    return;
                lastMove = now;
                break;
            case InputEventKind.MouseDown:
                if (button is null || !heldButtons.Add(e.Button))
                    return;
                surface.Focus();
                surface.Capture = true;
                break;
            case InputEventKind.MouseUp:
                if (button is null || !heldButtons.Remove(e.Button))
                    return;
                surface.Capture = heldButtons.Count > 0;
                break;
        }
        var nx = Math.Clamp((double)(e.X - rect.Left) / Math.Max(1, rect.Width - 1), 0, 1);
        var ny = Math.Clamp((double)(e.Y - rect.Top) / Math.Max(1, rect.Height - 1), 0, 1);
        InputEvent?.Invoke(new(kind, OwnerRole.Human, nx, ny, Button: button, WheelDelta: e.Delta));
    }

    private void ForwardKeyDown(KeyEventArgs e)
    {
        if (OwnerRole != OwnerRole.Human)
            return;
        // Printable keys use KeyPress/Unicode, not both a virtual key and text.
        var key = e.KeyCode;
        var printable = key is >= Keys.A and <= Keys.Z or >= Keys.D0 and <= Keys.D9 or
            >= Keys.NumPad0 and <= Keys.Divide or >= Keys.OemSemicolon and <= Keys.OemBackslash or Keys.Space;
        if (!forwardedKeys.Contains(key) && printable && !e.Control && !e.Alt)
            return;
        forwardedKeys.Add(key);
        e.SuppressKeyPress = true;
        InputEvent?.Invoke(new(InputEventKind.KeyDown, OwnerRole.Human, VirtualKey: (ushort)key));
    }

    private void ForwardText(KeyPressEventArgs e)
    {
        if (OwnerRole != OwnerRole.Human || char.IsControl(e.KeyChar))
            return;
        e.Handled = true;
        if (char.IsHighSurrogate(e.KeyChar))
        {
            highSurrogate = e.KeyChar;
            return;
        }
        var high = highSurrogate;
        highSurrogate = null;
        if (!char.IsLowSurrogate(e.KeyChar))
            InputEvent?.Invoke(new(InputEventKind.TextInput, OwnerRole.Human, Text: e.KeyChar.ToString()));
        else if (high is { } h)
            InputEvent?.Invoke(new(InputEventKind.TextInput, OwnerRole.Human, Text: string.Concat(h, e.KeyChar)));
    }

    private void ReadFrame()
    {
        if (channel.TryReadFrame(ref scratch, out var frame, ref sequence))
            surface.UpdateFrame(frame, scratch);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            refresh.Dispose();
            channel.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class FramePanel : Panel
    {
        private Bitmap? bitmap;

        public FramePanel()
        {
            SetStyle(ControlStyles.Selectable, true);
            TabStop = true;
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = Color.FromArgb(24, 27, 32);
        }

        protected override bool IsInputKey(Keys keyData) => true;

        public Rectangle ImageBounds
        {
            get
            {
                if (bitmap is null || Width <= 0 || Height <= 0)
                    return Rectangle.Empty;
                var scale = Math.Min((double)Width / bitmap.Width, (double)Height / bitmap.Height);
                var w = Math.Max(1, (int)(bitmap.Width * scale));
                var h = Math.Max(1, (int)(bitmap.Height * scale));
                return new Rectangle((Width - w) / 2, (Height - h) / 2, w, h);
            }
        }

        public void UpdateFrame(FrameInfo frame, byte[] data)
        {
            if (bitmap is null || bitmap.Width != frame.Width || bitmap.Height != frame.Height)
            {
                var replacement = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppRgb);
                bitmap?.Dispose();
                bitmap = replacement;
            }
            var bits = bitmap.LockBits(new Rectangle(0, 0, frame.Width, frame.Height), ImageLockMode.WriteOnly, bitmap.PixelFormat);
            try
            {
                if (bits.Stride == frame.Stride && bits.Stride == frame.Width * 4)
                    Marshal.Copy(data, 0, bits.Scan0, frame.Stride * frame.Height);
                else
                    for (var row = 0; row < frame.Height; row++)
                        Marshal.Copy(data, row * frame.Stride, bits.Scan0 + row * bits.Stride, frame.Width * 4);
            }
            finally { bitmap.UnlockBits(bits); }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (bitmap is null)
            {
                TextRenderer.DrawText(e.Graphics, "正在等待子会话窗口帧…", Font, ClientRectangle, Color.WhiteSmoke,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            var bounds = ImageBounds;
            if (!bounds.IsEmpty)
                e.Graphics.DrawImage(bitmap, bounds);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                bitmap?.Dispose();
                bitmap = null;
            }
            base.Dispose(disposing);
        }
    }
}
